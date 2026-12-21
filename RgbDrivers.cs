using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleSyncRGB;

interface IRgbDriver
{
    Task Set(int color);
    Task Transition(int color)=>Set(color);
    Task Frame(int phase,int level,bool wave)=>Set(Rainbow.Color(phase,level));
    Task Mix(int color,int phase,int level)=>Set(Rainbow.Overlay(color,phase,level));
    Task Release();
    Task Check() => Task.CompletedTask;
    bool RefreshSolid => false;
}

sealed class Chroma : IRgbDriver,IDeviceDriver
{
    const string Endpoint="http://localhost:54235/razer/chromasdk";
    public RgbDevices Devices {get;}=new();
    ChromaTarget[]? targets;
    readonly HashSet<string> painted=[];
    int changed;
    public void Invalidate()=>Interlocked.Exchange(ref changed,1);
    (int Color,int Phase,int Level,bool Wave) last;
    async Task Scan()
    {
        var found=await ChromaDevices.Discover();
        targets=found;
        Devices.Publish(found.Select(x=>x.Device).ToArray());
    }
    static readonly HttpClient Client=new(new HttpClientHandler {
        UseProxy=false,AllowAutoRedirect=false,UseCookies=false
    }) {Timeout=TimeSpan.FromSeconds(2),MaxResponseContentBufferSize=16384};
    string? session;
    O11Wave? chassis;
    long retrySession;
    int missedHeartbeats;
    long nextProbe;
    internal bool DirectCase=>chassis!=null;

    void CloseCase()
    {
        chassis?.Dispose();
        chassis=null;
    }

    internal async Task Reopen()
    {
        CloseCase();
        nextProbe=retrySession=0;
        if(session!=null) {
            try {await Check();}
            catch {try {await EndSession();} catch {}}
        }
    }

    internal static string Validate(string? address)
    {
        // Accept only Chroma's per-app loopback port. Reconstruct the entire URL.
        if(!Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.Port<1024 ||
           address!=$"http://localhost:{uri.Port}/chromasdk") throw new IOException();
        return address;
    }

    public Task Set(int color)=>PaintAll(color,0,0,false);
    public Task Transition(int color)=>PaintAll(color,0,0,false,transition:true);
    public Task Frame(int phase,int level,bool wave)=>PaintAll(wave ? 0 : Rainbow.Color(phase,level),phase,level,wave);

    public Task Mix(int color,int phase,int level)=>PaintAll(color,phase,level,true);

    internal static object Grid(string device,int phase,int level,int color=0)
    {
        var (rows,cols)=device switch {
            "keyboard"=>(6,22),"mouse"=>(9,7),"keypad"=>(4,5),"mousepad"=>(1,15),_=>(1,5)
        };
        var grid=new int[rows][];
        for(int y=0;y<rows;y++) {
            grid[y]=new int[cols];
            for(int x=0;x<cols;x++) {
                int offset=device=="mouse" ? y*Rainbow.Turn/rows : x*Rainbow.Turn/cols;
                grid[y][x]=Rainbow.Overlay(color,phase-offset,level);
            }
        }
        return rows==1 ? grid[0] : grid;
    }

    async Task Register()
    {
        if(session==null)
        {
            using var registration=await Client.PostAsJsonAsync(Endpoint,new {
                title="SimpleSyncRGB",description="Local RGB control",category="application",
                author=new {name="SimpleSyncRGB",contact="https://github.com/Bin2hellnbak/SimpleSyncRGB"},
                device_supported=ChromaDevices.Channels
            });
            var info=await registration.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            session=Validate(info.GetProperty("uri").GetString());
            missedHeartbeats=0;
        }
    }

    async Task PaintAll(int color,int phase,int level,bool wave,bool transition=false)
    {
        last=(color,phase,level,wave);
        if(targets==null) await Scan();
        var routes=targets!;
        bool hasCase=routes.Any(x=>x.Device==ChromaDevices.Case);
        bool useCase=hasCase && Devices.Enabled(ChromaDevices.Case);
        bool handled=false;
        if(!useCase && chassis!=null) {
            await chassis.Paint(0,0);
            CloseCase();
            nextProbe=0;
        }
        if(useCase && chassis==null && Environment.TickCount64>=nextProbe) {
            nextProbe=Environment.TickCount64+30000;
            try {chassis=await O11Wave.Open();} catch { /* Chroma fallback */ }
        }
        if(chassis!=null) {
            // Hold Synapse ownership across every effect. Registration alone
            // stops its periodic profile writes. Only USB sends colour data.
            if(session==null && Environment.TickCount64>=retrySession) {
                retrySession=Environment.TickCount64+15000;
                try {
                    await Register();
                    await Task.Delay(200); // let the initial Synapse reset settle
                } catch { /* direct USB also works without the Chroma service */ }
            }
            handled=await chassis.Paint(color,wave ? level : 0,transition:transition);
            if(!handled) {
                CloseCase();
                nextProbe=Environment.TickCount64+30000;
            }
        }
        // Keep the case-only path free of REST colour writes.
        if(handled && routes.Length==1 && painted.Count==0) return;
        if(session==null) {
            if(!routes.Any(t=>Devices.Enabled(t.Device))) return;
            try {await Register();} catch when(handled) {return;}
        }
        async Task<bool> Paint(ChromaTarget route)
        {
            var d=route.Device;
            if(d==ChromaDevices.Case && (handled || !useCase)) return false;
            string path=d==ChromaDevices.Case?"chromalink":d.Key;
            if(!Devices.Enabled(d)) return false;
            try {
                string effect=wave ? (path=="mouse" ? "CHROMA_CUSTOM2" : "CHROMA_CUSTOM") : "CHROMA_STATIC";
                object param=!wave ? new {color} : route.Specific
                    ? ModelGrid(route.Rows,route.Columns,phase,level,color) : Grid(path,phase,level,color);
                using var reply=await Client.PutAsJsonAsync(session+"/"+path,new {effect,param});
                if(!reply.IsSuccessStatusCode) return false;
                var result=await reply.Content.ReadFromJsonAsync<JsonElement>();
                return result.GetProperty("result").GetInt32()==0;
            } catch {return false;}
        }
        foreach(string old in painted.ToArray()) {
            if(routes.Any(t=>t.Device.Key==old && Devices.Enabled(t.Device))) continue;
            try {using var ignored=await Client.PutAsJsonAsync(session+"/"+old,new {effect="CHROMA_NONE"});} catch {}
            painted.Remove(old);
        }
        if(!routes.Any(t=>Devices.Enabled(t.Device))) {await EndSession();return;}
        var ok=await Task.WhenAll(routes.Select(Paint));
        for(int i=0;i<ok.Length;i++) if(ok[i] && routes[i].Device!=ChromaDevices.Case) painted.Add(routes[i].Device.Key);
        if(!handled && !ok.Any(v=>v)) throw new IOException();
    }

    internal static int[][] ModelGrid(int rows,int columns,int phase,int level,int color)
    {
        var grid=new int[rows][];
        for(int y=0;y<rows;y++) {
            grid[y]=new int[columns];
            for(int x=0;x<columns;x++)
                grid[y][x]=Rainbow.Overlay(color,phase-(columns>1?x*Rainbow.Turn/columns:y*Rainbow.Turn/rows),level);
        }
        return grid;
    }

    public async Task Check()
    {
        if(Interlocked.Exchange(ref changed,0)!=0 && targets!=null) {
            var previous=targets;
            await Scan();
            if(!previous.SequenceEqual(targets!)) {
                nextProbe=0;
                await PaintAll(last.Color,last.Phase,last.Level,last.Wave);
            }
        }
        if(chassis==null && session==null) return;
        if(chassis!=null) {
            await chassis.Check();
            // Reacquire and repaint once if Synapse starts after SimpleSyncRGB.
            if(session==null) {
                if(Environment.TickCount64<retrySession) return;
                retrySession=Environment.TickCount64+15000;
                try {await Register();} catch {return;}
                await Task.Delay(200);
                if(targets!.Length>1)
                    await PaintAll(last.Color,last.Phase,last.Level,last.Wave);
                await chassis.Restore();
                return;
            }
        }
        try {
            using var reply=await Client.PutAsync(session+"/heartbeat",null);
            var result=await reply.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            if(!result.TryGetProperty("tick",out _)) throw new IOException();
            missedHeartbeats=0;
        }
        catch when(chassis!=null) {
            // A slow or expired REST session must not drop a healthy USB
            // connection or fade the case up from black during game launch.
            if(++missedHeartbeats<2) return;
            try {await EndSession();} catch {}
            retrySession=0;
            if(painted.Count!=0) painted.Clear();
        }
    }

    public async Task Release()
    {
        targets=null;
        painted.Clear();
        bool direct=DirectCase;
        CloseCase();
        nextProbe=0;
        // Return ownership through Chroma so Synapse can restore its profile.
        retrySession=0;
        if(direct && session==null) await Register();
        await EndSession();
    }

    async Task EndSession()
    {
        string? url=session;
        session=null;
        if(url!=null) using(await Client.DeleteAsync(url)) {}
    }
}

// Corsair iCUE SDK 4.0.84 x64. A single SDK connection owns a shared layer.
interface IReconnectableRgb : IRgbDriver
{
    bool Listening {get;}
    bool Online {get;}
    int Revision {get;}
}

sealed class Icue : IReconnectableRgb,IDeviceDriver
{
    public RgbDevices Devices {get;}=new();
    const string Dll="iCUESDK.x64_2019.dll";
    const string Digest="D72FD819B91FD1D3B0C3DB2EA17A47DCFE3B38E26269AA967ECFEE10D2E93884";
    [StructLayout(LayoutKind.Sequential,Size=396)]
    struct Device { public uint Type; public byte Id; } // type, 3 x char[128], 2 x int
    [StructLayout(LayoutKind.Sequential)]
    struct Position { public uint Id; public double X,Y; }
    [StructLayout(LayoutKind.Sequential)]
    struct Led { public uint Id; public byte R,G,B,A; }
    delegate void Changed(nint context,nint data);
    static TaskCompletionSource? ready;
    static volatile int state;
    static int revision,session;
    int? subscribed;
    volatile int memorySession;
    long firstWrite;
    internal void RescanAfterSleep()
    {
        layouts.Clear();
        Interlocked.Exchange(ref firstWrite,0);
        memorySession=-1;
    }

    public bool ReadyForAura {
        get {
            long first=Interlocked.Read(ref firstWrite);
            return Online && first>0 && (memorySession==Volatile.Read(ref session) ||
                Environment.TickCount64-first>=15000);
        }
    }
    public bool Listening=>connected;
    public bool Online=>state==6;
    public int Revision=>Volatile.Read(ref revision);
    // Callbacks run on the SDK thread. Defer all writes to the serialized light monitor.
    static readonly Changed DeviceChanged=(_,data)=>{
        if(Marshal.ReadInt32(data)==1) Interlocked.Increment(ref revision);
    };
    static readonly Changed Callback=(_,data)=>{
        state=Marshal.ReadInt32(data);
        Interlocked.Increment(ref revision);
        if(state==6) {Interlocked.Increment(ref session);ready?.TrySetResult();}
        if(state==4) ready?.TrySetException(new IOException());
    };
    bool connected;
    const DllImportSearchPath Safe=DllImportSearchPath.AssemblyDirectory|DllImportSearchPath.System32;
    [DllImport(Dll),DefaultDllImportSearchPaths(Safe)] static extern int CorsairConnect(Changed callback,nint context);
    [DllImport(Dll),DefaultDllImportSearchPaths(Safe)] static extern int CorsairDisconnect();
    [DllImport(Dll),DefaultDllImportSearchPaths(Safe)] static extern int CorsairSubscribeForEvents(Changed callback,nint context);
    [DllImport(Dll),DefaultDllImportSearchPaths(Safe)] static extern int CorsairUnsubscribeFromEvents();
    [DllImport(Dll),DefaultDllImportSearchPaths(Safe)] static extern int CorsairGetDevices(ref int filter,int capacity,[Out] Device[] devices,out int count);
    [DllImport(Dll),DefaultDllImportSearchPaths(Safe)] static extern int CorsairGetLedPositions(nint id,int capacity,[Out] Position[] positions,out int count);
    [DllImport(Dll),DefaultDllImportSearchPaths(Safe)] static extern int CorsairSetLedColors(nint id,int count,Led[] colors);

    async Task Connect()
    {
        using var file=File.OpenRead(Path.Combine(AppContext.BaseDirectory,Dll));
        if(Convert.ToHexString(SHA256.HashData(file))!=Digest) throw new IOException();
        ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
        if(CorsairConnect(Callback,0)!=0) throw new IOException();
        connected=true;
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    sealed record Layout(int DeviceIndex,Led[] Leds,int[] Offsets,RgbDevice Target) { public bool Active; }
    readonly List<Layout> layouts=[];
    readonly Device[] devices=new Device[64];
    int layoutRevision=-1;
    long rescan;

    public Task Set(int color)=>Write(color,0,0,false);
    public Task Frame(int phase,int level,bool wave)=>Write(wave ? 0 : Rainbow.Color(phase,level),phase,level,wave);
    public Task Mix(int color,int phase,int level)=>Write(color,phase,level,true);

    async Task Write(int color,int phase,int level,bool wave)
    {
        if(!connected) await Connect();
        if(!Online) throw new IOException();
        int current=Volatile.Read(ref session);
        if(subscribed!=current && CorsairSubscribeForEvents(DeviceChanged,0)==0)
            subscribed=current;
        var handle=GCHandle.Alloc(devices,GCHandleType.Pinned);
        int applied=0;
        try {
            int revisionNow=Revision;
            if(layouts.Count==0 || layoutRevision!=revisionNow || Environment.TickCount64>=rescan) {
                Scan(handle);
                layoutRevision=revisionNow;
                rescan=Environment.TickCount64+30000;
            }
            foreach(var layout in layouts) {
                var leds=layout.Leds;
                bool include=Devices.Enabled(layout.Target);
                if(!include && !layout.Active) {
                    if(devices[layout.DeviceIndex].Type==128) memorySession=current;
                    applied++;continue;
                }
                for(int j=0;j<leds.Length;j++) {
                    int rgb=wave ? Rainbow.Overlay(color,phase-layout.Offsets[j],level) : color;
                    leds[j].A=include?(byte)255:(byte)0;
                    leds[j].R=(byte)rgb;
                    leds[j].G=(byte)(rgb>>8);
                    leds[j].B=(byte)(rgb>>16);
                }
                nint id=handle.AddrOfPinnedObject()+layout.DeviceIndex*Marshal.SizeOf<Device>()+4;
                if(CorsairSetLedColors(id,leds.Length,leds)==0) {
                    layout.Active=include;
                    applied++;
                    if(devices[layout.DeviceIndex].Type==128) memorySession=current;
                } else rescan=Math.Min(rescan,Environment.TickCount64+2000);
            }
        }
        finally {handle.Free();}
        if(applied==0) throw new IOException();
        Interlocked.CompareExchange(ref firstWrite,Environment.TickCount64,0);
    }

    internal static int[] StripOffsets(double[] positions)
    {
        var order=Enumerable.Range(0,positions.Length).OrderBy(i=>positions[i]).ToArray();
        var steps=order.Zip(order.Skip(1),(a,b)=>positions[b]-positions[a]).Where(d=>d>0).Order().ToArray();
        var result=new int[order.Length];
        if(steps.Length==0) return result;
        double gap=steps[(steps.Length-1)/2]*2.5;
        for(int start=0;start<order.Length;) {
            int end=start+1;
            while(end<order.Length && positions[order[end]]-positions[order[end-1]]<=gap) end++;
            for(int i=start;i<end;i++) result[order[i]]=(i-start)*Rainbow.Turn/(end-start);
            start=end;
        }
        return result;
    }

    void Scan(GCHandle handle)
    {
        layouts.Clear();
        int filter=-1;
        if(CorsairGetDevices(ref filter,devices.Length,devices,out int count)!=0 || count is <1 or >64)
            throw new IOException();
        // iCUE 4.0.84 rejects a larger capacity even for small devices.
        var positions=new Position[512];
        var found=new List<RgbDevice>();
        for(int i=0;i<count;i++)
            {

                nint id=handle.AddrOfPinnedObject()+i*Marshal.SizeOf<Device>()+4;
                if(CorsairGetLedPositions(id,positions.Length,positions,out int length)!=0 || length is <1 or >512) continue;
                // Follow physical coordinates, including reversed strips. On DIMMs
                // sweep up each stick with a small phase shift between slots.
                var points=positions.Take(length).ToArray();
                double left=points.Min(p=>p.X),top=points.Min(p=>p.Y);
                double w=points.Max(p=>p.X)-left,h=points.Max(p=>p.Y)-top;
                // A controller reports LED runs separated by a gap wider than
                // the normal pitch. Give each run a complete, continuous turn.
                var offsets=devices[i].Type==64 && h==0 ? StripOffsets(points.Select(p=>p.X).ToArray()) : new int[length];
                var leds=new Led[length];
                for(int j=0;j<length;j++) {
                    leds[j]=new(){Id=points[j].Id,A=255};
                    if(devices[i].Type==64 && h==0 && w>0) continue;
                    double x=(points[j].X-left)/Math.Max(w,1),y=(points[j].Y-top)/Math.Max(h,1);
                    double fraction=w==0 && h==0 ? (double)j/length :
                        devices[i].Type==128 ? (1-y)*0.9+x*0.22 :
                        (w>=h ? x : y)*0.95;
                    offsets[j]=(int)(fraction*Rainbow.Turn)%Rainbow.Turn;
                }
                string Field(int offset) {
                    var bytes=new byte[128];
                    Marshal.Copy(id+offset,bytes,0,128);
                    int end=Array.IndexOf(bytes,(byte)0);
                    return System.Text.Encoding.UTF8.GetString(bytes,0,end<0?128:end).Trim();
                }
                string name=RgbDevices.Clean(Field(256));
                if(name.Length==0) name="iCUE device";
                uint type=devices[i].Type;
                string serial=Field(128);
                string key=RgbDevices.Id(type+"|"+name+"|"+(serial.Length==0?Field(0):serial));
                found.Add(new(key,name,length==1?"1 LED":length+" LEDs",type));
                layouts.Add(new(i,leds,offsets,found[^1]));
            }
        var numbered=RgbDevices.Number(found);
        for(int i=0;i<layouts.Count;i++) layouts[i]=layouts[i] with {Target=numbered[i]};
        Devices.Publish(numbered);
    }

    public Task Release()
    {
        if(connected)
        {
            if(subscribed.HasValue) CorsairUnsubscribeFromEvents();
            subscribed=null;
            CorsairDisconnect();
        }
        Interlocked.Exchange(ref firstWrite,0);
        layouts.Clear();
        connected=false;
        ready=null;
        state=0;
        return Task.CompletedTask;
    }
}
