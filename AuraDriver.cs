using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading.Channels;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using System.Diagnostics;

namespace SimpleSyncRGB;

// Isolate slow or unavailable ASUS service calls from the tray and HTTPS server.
// Inherited anonymous pipes carry only RGB integers and device status.
sealed class AuraDriver(Func<bool>? waitForCorsair=null) : IRgbDriver,IDeviceDriver
{
    public RgbDevices Devices {get;}=new();
    public static string Label(uint kind)=>kind switch {
        0x11000=>"LED strip",0x12000=>"All-in-one PC",0x91000=>"Mouse mat",_=> (kind>>16) switch {
            1=>"Motherboard",2=>"GPU",3=>"Display",4=>"Headset",5=>"Microphone",6=>"Storage",
            7=>"Memory",8=>"Keyboard",9=>"Mouse",11=>"Case",12=>"Projector",13=>"Cooler",_=>"Aura device"}
    };

    internal static async Task<RgbDevice[]> Inventory(Stream stream,CancellationToken stop)
    {
        var bytes=new byte[256];
        await stream.ReadExactlyAsync(bytes.AsMemory(0,1),stop);
        int count=bytes[0];
        if(count is 0 or >64) throw new IOException();
        var items=new RgbDevice[count];
        for(int i=0;i<count;i++) {
            await stream.ReadExactlyAsync(bytes.AsMemory(0,7),stop);
            uint kind=BitConverter.ToUInt32(bytes);
            int leds=BitConverter.ToUInt16(bytes,4),len=bytes[6];
            if(kind==0 || leds is 0 or >2048 || len>240) throw new IOException();
            await stream.ReadExactlyAsync(bytes.AsMemory(0,len),stop);
            string name=RgbDevices.Clean(System.Text.Encoding.UTF8.GetString(bytes,0,len)).Trim();
            string label=Label(kind);
            if(name.Length==0) name=label;
            items[i]=new(RgbDevices.Id(kind+"|"+name),name,label+" · "+leds+" LEDs",kind,
                kind!=0x11000 && (kind>>16)!=7);
        }
        return RgbDevices.Number(items);
    }

    internal static byte[] SelectedPacket(int color,int phase,int level,ulong mask)
    {
        var data=new byte[14];
        BlendPacket(color,phase,level).CopyTo(data,0);
        BitConverter.TryWriteBytes(data.AsSpan(6),mask);
        return data;
    }

    Process? worker;
    readonly record struct Output(int Color,int Phase=0,int Level=0);
    Channel<Output>? updates;
    Task? pump;
    CancellationTokenSource? cancel;
    int service,directId;
    bool reconnectBlend;
    volatile string status="Connecting to Aura";
    public string Status=>status;

    // LightingService can reload its black profile after input or unlock while
    // the same SDK objects still acknowledge every write. Watch metadata only.
    readonly AuraProfileWatch profile=new();
    static long ProfileStamp()
    {
        try {
            var file=new FileInfo(ScriptPath);
            return file.Exists ? file.LastWriteTimeUtc.Ticks : 0;
        } catch(IOException) {return 0;}
        catch(UnauthorizedAccessException) {return 0;}
    }

    internal bool ProfileReplaced()=>Streaming && profile.Changed(ProfileStamp(),Environment.TickCount64);

    static int ServiceId(string name="LightingService")
    {
        var processes=Process.GetProcessesByName(name);
        try {return processes.FirstOrDefault(p=>p.SessionId==0)?.Id ??
            (name=="LightingService" ? throw new IOException() : 0);}
        finally {foreach(var process in processes) process.Dispose();}
    }

    internal static Channel<T> Queue<T>()=>Channel.CreateBounded<T>(new BoundedChannelOptions(1) {
        SingleReader=true,SingleWriter=true,FullMode=BoundedChannelFullMode.DropOldest
    });

    // Keep only the latest slider value. A reply wakes the pump immediately,
    // independently of the periodic service health check.
    internal static async Task Drain<T>(ChannelReader<T> reader,Func<T,Task> send)
    {
        while(await reader.WaitToReadAsync().ConfigureAwait(false)) {
            if(reader.TryRead(out var color)) await send(color).ConfigureAwait(false);
        }
    }

    bool IRgbDriver.RefreshSolid=>Streaming;
    internal bool Static=>status.StartsWith("Static",StringComparison.Ordinal);
    internal bool FramePending=>pump is {IsCompleted:false} && updates?.Reader.Count>0;
    internal bool Streaming=>status.StartsWith("Direct",StringComparison.Ordinal);
    internal static int Pack(int phase,int level)=>1<<24 | level<<16 | phase;
    public Task Frame(int phase,int level,bool wave)=>wave ? Mix(0,phase,level) : Set(Rainbow.Color(phase,level));
    public Task Mix(int color,int phase,int level)=>Enqueue(new(color,phase,level));
    public Task Set(int color)=>Enqueue(new(color));

    Task Enqueue(Output color)
    {
        if(updates==null) {
            service=ServiceId();
            directId=ServiceId("DeskLinkAura");
            profile.Start(ProfileStamp());
            status="Connecting to Aura";
            updates=Queue<Output>();
            cancel=new();
            pump=Run(updates.Reader,directId!=0,cancel.Token);
        }
        if(pump!.IsCompleted || !updates.Writer.TryWrite(color)) throw new IOException();
        return Task.CompletedTask;
    }

    internal static async Task SendDirect(Stream stream,int value,CancellationToken token,bool extended=false)
    {
        var rgb=new byte[]{(byte)value,(byte)(value>>8),(byte)(value>>16)};
        if(extended) rgb=[..rgb,(byte)(value>>24)];
        await stream.WriteAsync(rgb,token);
        var ack=new byte[1];
        await stream.ReadExactlyAsync(ack,token);
        if(ack[0]!=3) throw new IOException("Both ASUS targets must acknowledge the update.");
    }

    internal static byte[] BlendPacket(int rgb,int phase,int level)=>
        [(byte)rgb,(byte)(rgb>>8),(byte)(rgb>>16),(byte)phase,(byte)(phase>>8),(byte)level];

    async Task Run(ChannelReader<Output> reader,bool tryDirect,CancellationToken stop)
    {
        if(tryDirect) {
            // Keep device enumeration out of iCUE's initial RAM discovery.
            // Delay before reading so changes during sign-in are coalesced.
            long start=Environment.TickCount64;
            while(waitForCorsair?.Invoke()==true && Environment.TickCount64-start<60000) {
                status="Waiting for iCUE";
                await Task.Delay(500,stop);
            }
            tryDirect=waitForCorsair?.Invoke()!=true;
        }
        static NamedPipeClientStream Pipe(int version)=>new(".","DeskLink.Aura.RGB."+version,PipeDirection.InOut,
            PipeOptions.Asynchronous,TokenImpersonationLevel.Anonymous);
        using var multi=Pipe(4);
        RgbDevice[]? inventory=null;
        using var blend=Pipe(3);
        using var modern=Pipe(2);
        using var legacy=Pipe(1);
        var direct=blend;
        bool cold=true;
        ulong lastMask=0,lastAck=0;
        long partialSince=0;
        try {
            if(tryDirect) {
                status="Connecting to direct Aura";
                try {
                    // The service owns a single pipe. Closing the previous
                    // session can take over a second while Aura releases COM.
                    int timeout=reconnectBlend ? 5500 : 500;
                    reconnectBlend=false;
                    try {
                        try {await multi.ConnectAsync(timeout,stop);direct=multi;}
                        catch(TimeoutException) {await blend.ConnectAsync(500,stop);}
                    }
                    catch(TimeoutException) {
                        direct=modern;
                        try {await modern.ConnectAsync(400,stop);}
                        catch(TimeoutException) {
                            direct=legacy;
                            await legacy.ConnectAsync(1000,stop);
                        }
                    }
                }
                catch(Exception ex) when(ex is IOException or TimeoutException or UnauthorizedAccessException) {
                    tryDirect=false;
                }
            }
            await Drain(reader,async value=>{
                stop.ThrowIfCancellationRequested();
                bool wave=value.Level>0;
                int uniform=Rainbow.Overlay(value.Color,value.Phase,value.Level);
                if(tryDirect) {
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(cold ? 45000 : 2000);
                    try {
                        if(direct==multi) {
                            reconnectBlend=true;
                            if(inventory==null) {
                                await direct.WriteAsync(new byte[]{68,76,66,52},timeout.Token);
                                inventory=await Inventory(direct,timeout.Token);
                                Devices.Publish(inventory);
                            }
                            ulong mask=RgbDevices.Mask(inventory,Devices.Enabled);
                            await direct.WriteAsync(SelectedPacket(value.Color,value.Phase,value.Level,mask),timeout.Token);
                            var response=new byte[8];
                            await direct.ReadExactlyAsync(response,timeout.Token);
                            ulong ack=BitConverter.ToUInt64(response);
                            if((ack & ~mask)!=0 || (mask!=0 && ack==0)) throw new IOException();
                            if(mask==ack || mask!=lastMask) partialSince=0;
                            if(mask!=ack) {
                                long now=Environment.TickCount64;
                                if(partialSince==0) partialSince=now;
                                else if(now-partialSince>=10000) throw new IOException();
                            }
                            if(cold || mask!=lastMask || ack!=lastAck) {
                                lastMask=mask;lastAck=ack;
                                var selected=inventory.Where((d,i)=>(ack&(1UL<<i))!=0).ToArray();
                                status=ack==0?"Direct · No devices selected":
                                    ack!=mask?"Direct · Some devices unavailable":
                                    selected.Length==2 && selected.Any(d=>d.Kind==65536) && selected.Any(d=>d.Kind==131072)
                                    ?"Direct · Motherboard + GPU":"Direct · "+selected.Length+" connected";
                            }
                            cold=false;
                            return;
                        }
                        if(Devices.HasOverrides) throw new IOException();
                        if(direct==blend) {
                            reconnectBlend=true;
                            await direct.WriteAsync(BlendPacket(value.Color,value.Phase,value.Level),timeout.Token);
                            var ack=new byte[1];
                            await direct.ReadExactlyAsync(ack,timeout.Token);
                            if(ack[0]!=3) throw new IOException();
                        } else {
                            int old=direct==modern && wave && value.Color==0 ? Pack(value.Phase,value.Level) : uniform;
                            await SendDirect(direct,old,timeout.Token,direct==modern);
                        }
                        cold=false;
                        status=wave && direct==legacy ? "Direct · Update Aura for wave" : "Direct · Motherboard + GPU";
                        return;
                    }
                    catch(Exception ex) when(ex is IOException or OperationCanceledException) {
                        stop.ThrowIfCancellationRequested();
                        direct.Dispose();
                        tryDirect=false;
                    }
                }
                // Never let a legacy whole-profile write bypass device exclusions.
                if(Devices.HasOverrides || inventory!=null) throw new IOException();
                worker??=Process.Start(new ProcessStartInfo(Environment.ProcessPath!,"--aura-worker"){
                    UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardError=true,
                    WorkingDirectory=AppContext.BaseDirectory
                }) ?? throw new IOException();
                await worker.StandardInput.WriteLineAsync(uniform.ToString("X6"));
                string? reply=await worker.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15),stop);
                status=reply switch {
                    "1"=>"Static · Motherboard", "2"=>"Static · GPU", "3"=>"Static · Motherboard + GPU", _=>throw new IOException()
                };
            });
        }
        finally {
            using var process=worker;
            worker=null;
            if(process!=null && !process.HasExited) {
                process.StandardInput.Close();
                try {await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));}
                catch(TimeoutException) {if(!process.HasExited) process.Kill();}
            }
        }
    }

    public Task Check()
    {
        if(pump==null || pump.IsCompleted || worker?.HasExited==true ||
           ServiceId()!=service || ServiceId("DeskLinkAura")!=directId) throw new IOException();
        return Task.CompletedTask;
    }

    public async Task Release()
    {
        cancel?.Cancel();
        updates?.Writer.TryComplete();
        if(pump!=null) try {await pump;} catch {}
        cancel?.Dispose();
        cancel=null;
        updates=null;
        pump=null;
        status="Connecting to Aura";
    }

    // The generic Aura SDK starts every installed memory HAL even when the
    // enumeration filter excludes memory. The unprivileged fallback uses only LightingService.
    static readonly Guid Mediator=new("95775dc4-77aa-4e94-8cf6-68267eef1856");
    static readonly string ScriptPath=Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.ProgramFilesX86),"LightingService","script","LastScript.xml");

    static XElement Parse(string xml)
    {
        using var reader=XmlReader.Create(new StringReader(xml),new XmlReaderSettings {
            DtdProcessing=DtdProcessing.Prohibit, XmlResolver=null, MaxCharactersInDocument=524288
        });
        return XElement.Load(reader,LoadOptions.PreserveWhitespace);
    }

    internal static (double Hue,double Saturation,double Lightness) Hsl(int color)
    {
        double r=(color&255)/255d, g=((color>>8)&255)/255d, b=((color>>16)&255)/255d;
        double high=Math.Max(r,Math.Max(g,b)), low=Math.Min(r,Math.Min(g,b));
        double delta=high-low, light=(high+low)/2;
        if(delta==0) return (0,0,light);
        double hue=high==r ? (g-b)/delta : high==g ? (b-r)/delta+2 : (r-g)/delta+4;
        return ((hue+6)%6/6,delta/(1-Math.Abs(2*light-1)),light);
    }

    static int Mask(string? type)=>type switch {"Mainboard_Master"=>1,"VGA card"=>2,_=>0};

    internal static (string Script,int Applied) Paint(string script,string devices,int color)
    {
        var live=Parse(devices).Element("devicelist")!.Elements("device")
            .Select(d=>((string?)d.Element("type"),(string?)d.Element("model"))).ToHashSet();
        var root=Parse(script);
        if((string?)root.Element("header")!="AURA_3.0" || (string?)root.Element("app")!="AuraSync")
            throw new InvalidDataException();
        var effects=root.Element("effectList")!.Elements("effect").ToDictionary(e=>(string)e.Attribute("key")!);
        var (h,s,l)=Hsl(color);
        int applied=0;
        foreach(var group in root.Element("viewport")!.Elements("group")) {
            var key=(string)group.Attribute("key")!;
            var members=group.Elements("device").ToArray();
            if(members.Length!=1 || !key.StartsWith("StaticSingleEff",StringComparison.Ordinal)) continue;
            var device=members[0];
            var type=(string?)device.Element("type");
            int mask=Mask(type);
            if(mask==0 || !live.Contains((type,(string?)device.Element("model")))) continue;
            var value=effects[key].Element("initColor")!;
            value.Element("hue")!.Value=h.ToString("F6",CultureInfo.InvariantCulture);
            value.Element("saturation")!.Value=s.ToString("F6",CultureInfo.InvariantCulture);
            value.Element("lightness")!.Value=l.ToString("F6",CultureInfo.InvariantCulture);
            applied|=mask;
        }
        if(applied==0) throw new InvalidDataException("Select Static, Single in Armoury Crate");
        return (root.ToString(SaveOptions.DisableFormatting),applied);
    }

    static string ReadScript()
    {
        if(new FileInfo(ScriptPath).Length is <=0 or >524288) throw new InvalidDataException();
        return File.ReadAllText(ScriptPath);
    }

    // This indexed COM property takes the Aura profile first and the integer value last.
    static void Apply(object service,string xml)=>service.GetType().InvokeMember(
        "SetScript",BindingFlags.SetProperty,null,service,[xml,1]);

    public static void RunWorker()
    {
        if(!Console.IsInputRedirected || !Console.IsErrorRedirected) return;
        object? service=null;
        string? original=null,last=null;
        try {
            while(Console.ReadLine() is {Length:6} input &&
                int.TryParse(input,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out int color)) {
                service??=Activator.CreateInstance(Type.GetTypeFromCLSID(Mediator,true)!)!;
                string devices=((dynamic)service).get_QueryAllDevice();
                var current=ReadScript();
                var (script,mask)=Paint(current,devices,color);
                if(current.Trim()!=last?.Trim()) original=current;
                Apply(service,script);
                last=script;
                Console.Error.WriteLine(mask);
            }
        }
        catch(Exception) {Console.Error.WriteLine("0");}
        finally {
            // A newer Armoury Crate choice belongs to the user. Leave it alone.
            if(service!=null && original!=null && last!=null) {
                try {if(ReadScript().Trim()==last.Trim()) Apply(service,original);} catch {}
            }
        }
    }
}

// Ignore a temporarily missing profile during replacement. If a second change
// arrives during the cooldown, handle the latest one when it expires.
sealed class AuraProfileWatch
{
    long observed;
    long retryAfter;
    public void Start(long stamp)=>observed=stamp;

    public bool Changed(long stamp,long now)
    {
        if(stamp==0) return false;
        if(observed==0) observed=stamp;
        if(stamp==observed || now<retryAfter) return false;
        observed=stamp;
        retryAfter=now+30000;
        return true;
    }
}
