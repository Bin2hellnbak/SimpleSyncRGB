using System.Text.Json;
namespace SimpleSyncRGB;

sealed class Engine
{
    readonly string Folder;
    readonly SemaphoreSlim gate=new(1);
    readonly Chroma chroma=new();
    readonly TaskCompletionSource rgbReady=new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly SessionLighting lighting;
    public VendorLight Corsair {get;}
    public VendorLight Razer {get;}
    public VendorLight Aura {get;}
    public bool DynamicEnabled {get;private set;}
    string WindowsOptOut=>Path.Combine(Folder,"dynamic.disabled");
    // Integer milliseconds on disk and over IPC. One source of truth for all drivers.
    public const int MaxFade=5000,FadeStep=50,DefaultFade=750;
    volatile int fade=DefaultFade;
    public int FadeMs=>fade;
    string FadePath=>Path.Combine(Folder,"fade-ms.txt");
    static bool Valid(int value)=>value is >=0 and <=MaxFade && value%FadeStep==0;
    public async Task<int> SetFade(int value,CancellationToken stop=default)
    {
        if(!Valid(value)) return 400;
        await gate.WaitAsync(stop);
        try {
            if(fade==value) return 204;
            string temp=FadePath+".tmp";
            await File.WriteAllTextAsync(temp,value.ToString(System.Globalization.CultureInfo.InvariantCulture),stop);
            File.Move(temp,FadePath,true);
            fade=value;
            Signal();
            return 204;
        } finally {gate.Release();}
    }
    public event Action? Changed;
    void Signal() {
        Changed?.Invoke();
        try {if(EventWaitHandle.TryOpenExisting(Server.EventName,out var ev)) using(ev) ev.Set();} catch {}
    }
    internal static void Import(string folder,string legacy)
    {
        Directory.CreateDirectory(folder);
        string done=Path.Combine(folder,"imported");
        if(File.Exists(done)) return;
        bool existing=File.Exists(Path.Combine(legacy,"identity.bin"));
        foreach(string name in new[]{"aura.enabled","icue.enabled","chroma.enabled"}) {
            foreach(string suffix in new[]{"",".devices.json"}) {
                var source=Path.Combine(legacy,name+suffix);
                var target=Path.Combine(folder,name+suffix);
                if(File.Exists(source) && !File.Exists(target) && new FileInfo(source).Length<=65536)
                    File.Copy(source,target);
            }
        }
        if(!existing || File.Exists(Path.Combine(legacy,"dynamic.disabled")))
            File.WriteAllText(Path.Combine(folder,"dynamic.disabled"),"1");
        File.WriteAllText(done,"1");
    }

    internal Engine(string folder,string legacy,bool waitForBridge)
    {
        Folder=folder;
        Import(folder,legacy);
        try {
            if(File.Exists(FadePath) && new FileInfo(FadePath).Length<=16 &&
               int.TryParse(File.ReadAllText(FadePath),out int ms) && Valid(ms)) fade=ms;
        } catch(IOException) {} catch(UnauthorizedAccessException) {}
        DynamicEnabled=!File.Exists(WindowsOptOut);
        if(!waitForBridge) rgbReady.TrySetResult();
        var icue=new Icue();
        Corsair=new(Path.Combine(Folder,"icue.enabled"),icue,Signal,rgbReady.Task,readFade:()=>FadeMs);
        Razer=new(Path.Combine(Folder,"chroma.enabled"),chroma,Signal,rgbReady.Task,readFade:()=>FadeMs);
        Aura=new(Path.Combine(Folder,"aura.enabled"),new AuraDriver(()=>Corsair.State?.Controlled==true && !icue.ReadyForAura),Signal,rgbReady.Task,readFade:()=>FadeMs);
        icue.Devices.Conflict=d=>Aura.Enabled && d.Kind is (512 or 1024) ? "Managed by Aura" :
            RgbDevices.Reserved(d,false,Razer.Enabled);
        Aura.Devices!.Conflict=d=>RgbDevices.Reserved(d,Corsair.Enabled,Razer.Enabled);
        lighting=new(WindowsSession.Locked,Corsair,Razer,Aura);
    }

    public void Ready()=>rgbReady.TrySetResult();
    public void DevicesChanged()=>chroma.Invalidate();
    public void SessionChanged(bool locked)=>_=lighting.Change(session:locked);
    public void PowerChanged(bool suspend)
    {
        var transition=lighting.Change(sleep:suspend);
        // Windows gives the suspend broadcast a short deadline.
        if(suspend) try {transition.Wait(1150);} catch {}
    }
    public async Task EnableDynamic(bool value)
    {
        await gate.WaitAsync();
        try {
            if(value) File.Delete(WindowsOptOut);
            else {
                Directory.CreateDirectory(Folder);
                File.WriteAllText(WindowsOptOut,"1");
            }
            DynamicEnabled=value;
            Signal();
        }
        finally {gate.Release();}
    }
    public async Task SetVendor(VendorLight light,bool value)
    {
        await light.Enable(value);
        foreach(var other in new[]{Corsair,Aura})
            if(other!=light && other.Enabled) await other.SelectDevice();
    }


    public async Task Start()
    {
        await lighting.Current;
        await Task.WhenAll(Corsair.Resume(),Razer.Resume(),Aura.Resume());
        Signal();
    }
    public Task Close()=>Task.WhenAll(Corsair.Close(),Razer.Close(),Aura.Close());
    public Light? WindowsLight() {
        try {return DynamicEnabled?Lighting.Read():null;} catch {return null;}
    }
    public RgbState? Current() {
        var rows=new[]{Corsair.State,Razer.State,Aura.State};
        var vendor=rows.FirstOrDefault(s=>s?.Controlled==true && s.Enabled)
            ??rows.FirstOrDefault(s=>s?.Controlled==true);
        if(vendor!=null) return vendor;
        if(WindowsLight() is {} w) return new(w.Enabled,w.Level,w.R,w.G,w.B,true);
        return rows.FirstOrDefault(s=>s!=null);
    }
    public object Snapshot()=>new {icue=Corsair.State,chroma=Razer.State,aura=Aura.State,auraStatus=Aura.Status,light=WindowsLight(),fadeMs=FadeMs,dynamicEnabled=DynamicEnabled};

    public async Task<int> Manual(string body,bool vendorsOnly)
    {
        Ready();
        long start=Environment.TickCount64;
        var sends=new List<Task<int>>();
        foreach(var lamp in new[]{Corsair,Razer,Aura})
            if(lamp.Enabled) sends.Add(lamp.Command(body,()=>true,start));
        if(DynamicEnabled && !vendorsOnly) sends.Add(Command("light",body,false,CancellationToken.None));
        if(sends.Count==0) return 404;
        return (await Task.WhenAll(sends)).All(x=>x==204)?204:409;
    }

    async Task ClearLockHint()
    {
        await Task.Delay(1900);
        await lighting.Change(session:WindowsSession.Locked(),request:false);
    }
    public async Task<int> Command(string target,string body,bool mirror,CancellationToken stop)
    {
        if(target=="fade") {
            using var doc=JsonDocument.Parse(body,new(){MaxDepth=1});
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object || root.EnumerateObject().Count()!=1 ||
                !root.TryGetProperty("milliseconds",out var ms) || ms.ValueKind!=JsonValueKind.Number ||
                !ms.TryGetInt32(out int value)) return 400;
            return await SetFade(value,stop);
        }
        if(target=="prepareLock") {
            _=ClearLockHint();
            await lighting.Change(request:true);
            return 204;
        }
        if(target=="light") {
            await gate.WaitAsync(stop);
            try {
                if(!DynamicEnabled) return 404;
                Lighting.Apply(body);
                Signal();
                return 204;
            } finally {gate.Release();}
        }
        VendorLight? light=target switch {"icue"=>Corsair,"chroma"=>Razer,"aura"=>Aura,_=>null};
        if(light==null) return 404;
        bool Authorized()=>!stop.IsCancellationRequested;
        var result=await light.Command(body,Authorized);
        if(mirror && result is 204 or 409 && Aura.Enabled && (light==Corsair || light==Razer && !Corsair.Enabled) &&
            light.State!=Aura.State) await Aura.Command(body,Authorized);
        return result;
    }
}
