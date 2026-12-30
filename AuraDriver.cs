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
sealed class AuraDriver(Func<bool>? waitForCorsair=null,string? history=null) : IRgbDriver,IDeviceDriver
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
    readonly record struct Output(int Color,int Phase=0,int Level=0,bool Probe=false);
    readonly AuraRecovery recovery=new(history);
    readonly AuraScanGuard scans=new();
    internal void RefreshDevices()=>scans.Reset();
    Output latest;
    Channel<Output>? updates;
    Task? pump;
    CancellationTokenSource? cancel;
    int service,directId;
    bool reconnectBlend;
    volatile string status="Connecting to Aura";
    public string Status=>status+(Static || Streaming ? recovery.Warning : "")+
        (Static && scans.Paused ? " · Direct scan paused" : "");

    // LightingService can reload its black profile after input or unlock while
    // the same SDK objects still acknowledge every write. Watch metadata only.
    readonly AuraProfileWatch profile=new();
#if TESTING
    internal long TestStamp,TestNow;
    internal string? TestPipe;
    internal int ScanTimeout=45000;
#else
    const int ScanTimeout=45000;
#endif
    long ProfileStamp()
    {
#if TESTING
        return TestStamp;
#else
        try {
            var file=new FileInfo(ScriptPath);
            return file.Exists ? file.LastWriteTimeUtc.Ticks : 0;
        } catch(IOException) {return 0;}
        catch(UnauthorizedAccessException) {return 0;}
#endif
    }

    int ServiceId(string name="LightingService")
    {
#if TESTING
        return name=="LightingService" || TestPipe!=null ? 1 : 0;
#else
        var processes=Process.GetProcessesByName(name);
        try {return processes.FirstOrDefault(p=>p.SessionId==0)?.Id ??
            (name=="LightingService" ? throw new IOException() : 0);}
        finally {foreach(var process in processes) process.Dispose();}
#endif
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
            int vendor=ServiceId();
            if(vendor!=service) scans.Reset();
            service=vendor;
            directId=ServiceId("DeskLinkAura");
            status="Connecting to Aura";
            updates=Queue<Output>();
            cancel=new();
            pump=Run(updates.Reader,directId!=0 && !scans.Paused,cancel.Token);
        }
        latest=color;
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

    NamedPipeClientStream Pipe(int version)=>new(".",
#if TESTING
        (TestPipe??"SimpleSyncRGB.Test.NoService.")+version,
#else
        "DeskLink.Aura.RGB."+version,
#endif
        PipeDirection.InOut,
        PipeOptions.Asynchronous,TokenImpersonationLevel.Anonymous);

    static Process Worker()=>Process.Start(new ProcessStartInfo(Environment.ProcessPath!,"--aura-worker"){
        UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardError=true,
        WorkingDirectory=AppContext.BaseDirectory
    }) ?? throw new IOException();

    // Enumeration alone doesn't take control. Keep the static worker serving
    // commands until a new SDK session can cover the working devices too.
    sealed record Candidate(NamedPipeClientStream Pipe,RgbDevice[] Devices);
    async Task<Candidate?> TryDirect(CancellationToken stop)
    {
        var pipe=Pipe(4);
        bool requested=false;
        try {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(ScanTimeout);
            await pipe.ConnectAsync(250,timeout.Token);
            await pipe.WriteAsync(new byte[]{68,76,66,52},timeout.Token);
            requested=true;
            return new(pipe,await Inventory(pipe,timeout.Token));
        } catch(Exception ex) {
            if(requested && !stop.IsCancellationRequested && ex is OperationCanceledException)
                scans.TimedOut();
            pipe.Dispose();
            return null;
        }
    }

    // Don't drop an active direct session to rescan a board still absent
    // from LightingService. Isolate even read-only COM calls from rendering.
    static async Task<int> QueryLive(CancellationToken stop)
    {
        try {
            using var process=Worker();
            try {
                await process.StandardInput.WriteLineAsync("?");
                process.StandardInput.Close();
                var result=await process.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8),stop);
                return int.TryParse(result,out int mask) && mask is >=0 and <=3 ? mask : 0;
            } finally {if(!process.HasExited) process.Kill();}
        } catch {return 0;}
    }

    Task<int>? live;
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
        using var multi=Pipe(4);
        Task<Candidate?>? probe=null;
        Candidate? upgrade=null;
        RgbDevice[]? inventory=null;
        using var blend=Pipe(3);
        using var modern=Pipe(2);
        using var legacy=Pipe(1);
        var direct=blend;
        bool cold=true;
        ulong lastMask=0,lastAck=0;
        long partialSince=0;
        using var probing=CancellationTokenSource.CreateLinkedTokenSource(stop);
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
                if(!tryDirect && worker!=null) {
                    if(probe is {IsCompleted:true}) {
                        var candidate=await probe;
                        probe=null;
                        if(candidate!=null) {
                            ulong selection=RgbDevices.Mask(candidate.Devices,Devices.Enabled);
                            int coverage=AuraRecovery.Kinds(candidate.Devices,selection);
                            if(!Devices.HasOverrides && recovery.CanReplace(coverage)) {
                                upgrade=candidate;
                                direct=candidate.Pipe;
                                inventory=candidate.Devices;
                                Devices.Publish(inventory);
                                tryDirect=cold=true;
                            } else candidate.Pipe.Dispose();
                        }
                    }
                    if(!tryDirect && probe==null && (value.Probe || directId!=0) &&
                        recovery.Due(Environment.TickCount64,true)) {
                        if(directId!=0 && !scans.Paused && waitForCorsair?.Invoke()!=true) probe=TryDirect(probing.Token);
                        if(value.Probe || scans.Paused) {
                            bool paused=scans.Paused;
                            await worker.StandardInput.WriteLineAsync(paused?"inventory":"check");
                            var result=await worker.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10),stop);
                            if(!int.TryParse(result,out int report) || report<0 || report>(paused?15:3)) throw new IOException();
                            int eligible=report&3;
                            if(paused && scans.Returned(report>>2)) recovery.RetrySoon();
                            if(!recovery.NeedsWrite(eligible) && value.Probe) return;
                        }
                    } else if(value.Probe && !tryDirect) return;
                }
                bool wave=value.Level>0;
                int uniform=Rainbow.Overlay(value.Color,value.Phase,value.Level);
                if(tryDirect) {
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(cold ? ScanTimeout : 2000);
                    try {
                        if(direct==multi || upgrade!=null) {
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
                                else if(now-partialSince>=10000 && AuraRecovery.Kinds(inventory,mask&~ack)==0)
                                    throw new IOException();
                            }
                            if(cold || mask!=lastMask || ack!=lastAck) {
                                lastMask=mask;lastAck=ack;
                                recovery.ObserveDirect(inventory,mask,ack);
                                // ReleaseControl can rewrite LastScript.xml after the next
                                // pipe starts connecting. Baseline only after the first
                                // acknowledged frame, before publishing Direct status.
                                if(cold) {profile.Start(ProfileStamp());scans.Reset();}
                                var selected=inventory.Where((d,i)=>(ack&(1UL<<i))!=0).ToArray();
                                status=ack==0?"Direct · No devices selected":
                                    ack!=mask?"Direct · Some devices unavailable":
                                    selected.Length==2 && selected.Any(d=>d.Kind==65536) && selected.Any(d=>d.Kind==131072)
                                    ?"Direct · Motherboard + GPU":"Direct · "+selected.Length+" connected";
                            }
                            if(worker!=null) {
                                // The direct frame already owns the LEDs. Don't
                                // let the outgoing worker restore an old profile.
                                await worker.StandardInput.WriteLineAsync("handoff");
                                worker.StandardInput.Close();
                                worker.Dispose();
                                worker=null;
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
                        if(cold) {profile.Start(ProfileStamp());scans.Reset();}
                        cold=false;
                        recovery.Observe(3);
                        status=wave && direct==legacy ? "Direct · Update Aura for wave" : "Direct · Motherboard + GPU";
                        return;
                    }
                    catch(Exception ex) when(ex is IOException or OperationCanceledException) {
                        stop.ThrowIfCancellationRequested();
                        if(ex is OperationCanceledException) scans.TimedOut();
                        direct.Dispose();
                        tryDirect=false;
                    }
                }
                // Never let a legacy whole-profile write bypass device exclusions.
                if(Devices.HasOverrides || inventory!=null) throw new IOException();
                worker??=Worker();
                await worker.StandardInput.WriteLineAsync(uniform.ToString("X6"));
                string? reply=await worker.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15),stop);
                status=reply switch {
                    "1"=>"Static · Motherboard", "2"=>"Static · GPU", "3"=>"Static · Motherboard + GPU", _=>throw new IOException()
                };
                recovery.Observe(reply![0]-'0');
            });
        }
        finally {
            upgrade?.Pipe.Dispose();
            if(probe!=null) {probing.Cancel();(await probe)?.Pipe.Dispose();}
            using var process=worker;
            worker=null;
            if(process!=null && !process.HasExited) {
                process.StandardInput.Close();
                try {await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));}
                catch(TimeoutException) {if(!process.HasExited) process.Kill();}
            }
        }
    }

    public async Task Check()
    {
        if(pump==null || pump.IsCompleted || ServiceId()!=service) throw new IOException();
        int current=ServiceId("DeskLinkAura");
        if(current!=directId) {
            if(!Static) throw new IOException();
            directId=current;
            recovery.RetrySoon();
        }
        if(Static && !FramePending) updates!.Writer.TryWrite(latest with {Probe=true});
#if TESTING
        long now=TestNow;
#else
        long now=Environment.TickCount64;
#endif
        if(Streaming && profile.Changed(ProfileStamp(),now)) {
            // Reclaim the LEDs with the most recent frame. Keep the vendor's
            // fade, monitor sample and lock state intact during a profile reload.
            await Release();
            await Enqueue(latest);
            return;
        }
        if(!Streaming || recovery.Missing==0) {if(live is {IsCompleted:true}) live=null;return;}
        if(live is {IsCompleted:true}) {
            int available=await live;
            live=null;
            if((available&recovery.Missing)!=0 && waitForCorsair?.Invoke()!=true) {
                await Release();
                await Enqueue(latest);
            }
        } else if(live==null && recovery.Due(Environment.TickCount64,false))
            live=QueryLive(cancel!.Token);
    }

    public async Task Release()
    {
        cancel?.Cancel();
        if(live!=null) {await live;live=null;}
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

    internal static int LiveMask(string devices)=>Parse(devices).Element("devicelist")!.Elements("device")
        .Aggregate(0,(mask,d)=>mask|Mask((string?)d.Element("type")));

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
            while(Console.ReadLine() is {} input) {
                if(input=="handoff") {original=null;return;}
                service??=Activator.CreateInstance(Type.GetTypeFromCLSID(Mediator,true)!)!;
                string devices=((dynamic)service).get_QueryAllDevice();
                if(input=="?") {Console.Error.WriteLine(LiveMask(devices));return;}
                var current=ReadScript();
                if(input=="check" || input=="inventory") {
                    int eligible=0;
                    try {eligible=Paint(current,devices,0).Applied;} catch(InvalidDataException) {}
                    Console.Error.WriteLine(input=="inventory" ? (LiveMask(devices)<<2)|eligible : eligible);
                    continue;
                }
                if(input.Length!=6 || !int.TryParse(input,NumberStyles.HexNumber,CultureInfo.InvariantCulture,out int color)) return;
                var (script,mask)=Paint(current,devices,color);
                if(current.Trim()!=last?.Trim()) original=current;
                Apply(service,script);
                last=script;
                Console.Error.WriteLine(mask);
            }
        }
        catch(Exception) {Console.Error.WriteLine("error");}
        finally {
            // A newer Armoury Crate choice belongs to the user. Leave it alone.
            if(service!=null && original!=null && last!=null) {
                try {if(ReadScript().Trim()==last.Trim()) Apply(service,original);} catch {}
            }
        }
    }
}

// Restarting the helper doesn't fix a hung vendor SDK. Keep this budget across
// pipe sessions and helper PID changes, including static fallback and unlock.
sealed class AuraScanGuard
{
    int timeouts;
    int previous=-1;
    internal bool Paused=>Volatile.Read(ref timeouts)>=2;
    internal void TimedOut()=>Interlocked.Increment(ref timeouts);
    internal void Reset()
    {
        previous=-1;
        Volatile.Write(ref timeouts,0);
    }
    internal bool Returned(int live)
    {
        bool added=previous>=0 && (live&~previous)!=0;
        previous=live;
        if(added) Reset();
        return added;
    }
}

// Only remember the two fixed, independently addressable ASUS classes.
// Don't persist device names or treat unplugged peripherals as failures.
sealed class AuraRecovery
{
    readonly string? path;
    int known;
    volatile int missing;
    int working;
    long next;
    int attempts;
    public int Missing=>missing;
    public string Warning=>missing switch {
        1=>" · Motherboard missing, retrying",
        2=>" · GPU missing, retrying",
        3=>" · Motherboard and GPU missing, retrying",
        _=>""
    };

    public AuraRecovery(string? path)
    {
        this.path=path;
        try {
            if(path!=null && File.Exists(path) && new FileInfo(path).Length==1 &&
                File.ReadAllText(path) is [>= '1' and <= '3'] text) known=text[0]-'0';
        } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
    }

    public static int Kinds(RgbDevice[] list,ulong mask)
    {
        int value=0;
        for(int i=0;i<list.Length;i++) if((mask&(1UL<<i))!=0)
            value|=list[i].Kind switch {65536=>1,131072=>2,_=>0};
        return value;
    }

    public void ObserveDirect(RgbDevice[] list,ulong selected,ulong ack)
    {
        int present=Kinds(list,ulong.MaxValue);
        int enabled=Kinds(list,selected);
        Observe(Kinds(list,ack),present&~enabled,enabled);
    }

    public void Observe(int applied,int disabled=0,int expected=0)
    {
        int updated=(known|applied|expected)&~disabled;
        if(updated!=known) {
            known=updated;
            if(path!=null) try {
                File.WriteAllText(path+".tmp",known.ToString(CultureInfo.InvariantCulture));
                File.Move(path+".tmp",path,true);
            } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) {}
        }
        working=applied;
        int absent=known&~applied;
        if(absent!=missing) RetrySoon();
        missing=absent;
    }

    public bool NeedsWrite(int eligible)
    {
        // Removing an unavailable device doesn't require a colour write.
        // Only add it back to 'working' after we actually apply a frame.
        bool returned=(eligible&~working)!=0;
        Observe(working&eligible);
        return returned;
    }

    // A missing board must not keep a functioning GPU on the one-Hz
    // fallback. Direct mode still checks for the board independently.
    public bool CanReplace(int coverage)=>coverage!=0 && (coverage&working)==working;

    public void RetrySoon() {lock(this) {attempts=0;next=0;}}

    public bool Due(long now,bool fallback)
    {
        lock(this) {
            if(now<next || (!fallback && missing==0)) return false;
            next=now+(attempts switch {0=>15000,1=>30000,2=>60000,_=>120000});
            attempts=Math.Min(3,attempts+1);
            return true;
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
