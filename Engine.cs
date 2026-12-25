using System.Text.Json;
using Windows.UI.ViewManagement;
namespace SimpleSyncRGB;

// Bind the displayed action to an explicit power command. A remote change
// while the menu is open must not invert the action the user clicked.
readonly record struct TrayPower(bool TurnOn)
{
    public string Label=>TurnOn?"Turn on":"Turn off";
    public string Body=>TurnOn ? """{"state":"ON"}""" : """{"state":"OFF"}""";
    public static TrayPower? For(RgbState? current)=>current==null ? null : new TrayPower(!current.Enabled);
}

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
    readonly SemaphoreSlim accentGate=new(1);
    UISettings? colours;
    volatile bool followAccent;
    volatile bool closed;
    int lastAccent=-1;
    public bool FollowAccent=>followAccent;
    string AccentPath=>Path.Combine(Folder,"follow-accent.enabled");

    void ListenForAccent(bool enable)
    {
        if(enable && colours==null) {
            var settings=new UISettings();
            settings.ColorValuesChanged+=AccentChanged;
            colours=settings;
        } else if(!enable && colours!=null) {
            colours.ColorValuesChanged-=AccentChanged;
            colours=null;
        }
    }

    int accentPending;
    void AccentChanged(UISettings sender,object args)
    {
        // Windows may announce several palette changes during one theme update.
        // Return to Windows immediately and sample once per short burst.
        if(Interlocked.Exchange(ref accentPending,1)==0) _=ReadPendingAccent();
    }

    async Task ReadPendingAccent()
    {
        await Task.Delay(40).ConfigureAwait(false);
        Interlocked.Exchange(ref accentPending,0);
        await RefreshAccent();
    }

    internal async Task RefreshAccent(bool force=false)
    {
        if(!followAccent) return;
        await accentGate.WaitAsync();
        try {
            if(closed || !followAccent) return;
            ListenForAccent(true);
            var colour=colours!.GetColorValue(UIColorType.Accent);
            await ApplyAccent(colour.R,colour.G,colour.B,force);
        } catch { /* A later Windows notification can retry the current accent. */ }
        finally {accentGate.Release();}
    }

    // Preserve brightness and power, including a lamp switched off while locked.
    // A newly selected vendor has no prior power state under our control.
    internal async Task ApplyAccent(byte r,byte g,byte b,bool force=false)
    {
        int rgb=r | g<<8 | b<<16;
        if(!followAccent || (!force && lastAccent==rgb)) return;
        var color=new {r,g,b};
        string body=JsonSerializer.Serialize(new {color});
        string initial=JsonSerializer.Serialize(new {state="ON",color});
        if(await ApplyLighting(body,false,initial)==204) lastAccent=rgb;
    }

    public async Task<int> SetFollowAccent(bool value,CancellationToken stop=default)
    {
        await accentGate.WaitAsync(stop);
        try {
            if(closed) return 503;
            if(value==followAccent) return 204;
            if(value) {
                ListenForAccent(true);
                try {File.WriteAllText(AccentPath,"1");}
                catch {ListenForAccent(false);throw;}
            } else {
                File.Delete(AccentPath);
                ListenForAccent(false);
            }
            lastAccent=-1;
            followAccent=value;
            Signal();
        } finally {accentGate.Release();}
        if(value) await RefreshAccent();
        return 204;
    }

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
    // The capture device lives only while at least one powered vendor is following.
    readonly object captureLock=new();
    CancellationTokenSource? capture;
    Task captureTask=Task.CompletedTask;
    internal volatile bool ScreenUnavailable;
    internal volatile int Preview=-1;
    internal bool HasVendor=>Corsair.Enabled || Razer.Enabled || Aura.Enabled;
    bool Watching=>Corsair.Watching || Razer.Watching || Aura.Watching;
    bool CanCapture=>!closed && !lighting.Dark && Watching;
#if TESTING
    internal Func<int?>? TestScreen;
#endif
    void UpdateCapture()
    {
        lock(captureLock) {
            if(!CanCapture) {
                capture?.Cancel();
                capture=null;
                ScreenUnavailable=false;
                Preview=-1;
            } else if(capture==null) {
                var owner=capture=new();
                var prior=captureTask;
                captureTask=Task.Run(async ()=>{
                    try {await prior;await WatchScreen(owner.Token);}
                    catch(OperationCanceledException) {}
                    finally {lock(captureLock) {if(capture==owner) capture=null;owner.Dispose();}}
                });
            }
        }
    }

    async Task WatchScreen(CancellationToken stop)
    {
        PrimaryScreen? source=null;
        int last=-1,idle=0;
        try {
            while(!stop.IsCancellationRequested) {
                try {
                    if(!CanCapture || WindowsSession.Locked()!=false) {
                        source?.Dispose();source=null;last=-1;Preview=-1;
                        await Task.Delay(350,stop);
                        continue;
                    }
                    int? colour;
#if TESTING
                    if(TestScreen!=null) colour=TestScreen();
                    else
#endif
                    colour=(source??=new PrimaryScreen()).Read();
                    if(stop.IsCancellationRequested || !CanCapture) continue;
                    if(colour is int rgb && (last<0 || Different(last,rgb))) {
                        Preview=last=rgb;
                        idle=0;
                    } else idle=Math.Min(12,idle+1);
                    if(last>=0) {
                        ScreenUnavailable=false;
                        long now=Environment.TickCount64;
                        Corsair.Sample(last,now);
                        Razer.Sample(last,now);
                        Aura.Sample(last,now);
                    }
                } catch(Exception ex) when(ex is not OperationCanceledException) {
                    source?.Dispose();source=null;last=-1;Preview=-1;
                    ScreenUnavailable=true;
                    await Task.Delay(2000,stop);
                }
                await Task.Delay(idle>=12 ? 210 : 85,stop);
            }
        } finally {source?.Dispose();}
    }

    static bool Different(int a,int b)=>b==0 ? a!=0 :
        Math.Abs((a&255)-(b&255))>=5 || Math.Abs((a>>8&255)-(b>>8&255))>=5 || Math.Abs((a>>16)-(b>>16))>=5;

    void Signal() {
        UpdateCapture();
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

    internal Engine(string folder,string legacy,bool waitForBridge,IRgbDriver? razerDriver=null)
    {
        Folder=folder;
        Import(folder,legacy);
        try {
            if(File.Exists(FadePath) && new FileInfo(FadePath).Length<=16 &&
               int.TryParse(File.ReadAllText(FadePath),out int ms) && Valid(ms)) fade=ms;
        } catch(IOException) {} catch(UnauthorizedAccessException) {}
        DynamicEnabled=!File.Exists(WindowsOptOut);
        followAccent=File.Exists(AccentPath);
        if(!waitForBridge) rgbReady.TrySetResult();
        var icue=new Icue();
        Corsair=new(Path.Combine(Folder,"icue.enabled"),icue,Signal,rgbReady.Task,readFade:()=>FadeMs);
        Razer=new(Path.Combine(Folder,"chroma.enabled"),razerDriver??chroma,Signal,rgbReady.Task,readFade:()=>FadeMs);
        Aura=new(Path.Combine(Folder,"aura.enabled"),new AuraDriver(()=>Corsair.State?.Controlled==true && !icue.ReadyForAura,
            Path.Combine(Folder,"aura.targets")),Signal,rgbReady.Task,readFade:()=>FadeMs);
        icue.Devices.Conflict=d=>Aura.Enabled && d.Kind is (512 or 1024) ? "Managed by Aura" :
            RgbDevices.Reserved(d,false,Razer.Enabled);
        Aura.Devices!.Conflict=d=>RgbDevices.Reserved(d,Corsair.Enabled,Razer.Enabled);
        lighting=new(WindowsSession.Locked,Corsair,Razer,Aura);
    }

    public void Ready()=>rgbReady.TrySetResult();
    public void DevicesChanged()=>chroma.Invalidate();
    public void SessionChanged(bool locked)=>_=SessionTransition(lighting.Change(session:locked));
    async Task SessionTransition(Task change)
    {
        UpdateCapture();
        await change;
        UpdateCapture();
    }
    public void PowerChanged(bool suspend)
    {
        var transition=SessionTransition(lighting.Change(sleep:suspend));
        // Windows gives the suspend broadcast a short deadline.
        if(suspend) try {transition.Wait(1150);} catch {}
        else if(followAccent) _=RefreshAccent();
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
        if(value && followAccent) await RefreshAccent(force:true);
    }
    public async Task SetVendor(VendorLight light,bool value)
    {
        var current=Current();
        await light.Enable(value);
        if(value && current is {Effect:"monitor"})
            await light.Command(JsonSerializer.Serialize(new {state=current.Enabled?"ON":"OFF",brightness=current.Level,effect="monitor"}),()=>true);
        foreach(var other in new[]{Corsair,Aura})
            if(other!=light && other.Enabled) await other.SelectDevice();
        if(value && followAccent) await RefreshAccent(force:true);
    }


    public async Task Start()
    {
        await lighting.Current;
        if(WindowsSession.Locked()==true) await lighting.Change(session:true);
        await Task.WhenAll(Corsair.Resume(),Razer.Resume(),Aura.Resume());
        if(followAccent) await RefreshAccent();
        Signal();
    }
    public async Task Close()
    {
        await accentGate.WaitAsync();
        try {closed=true;ListenForAccent(false);}
        finally {accentGate.Release();}
        UpdateCapture();
        await captureTask;
        await Task.WhenAll(Corsair.Close(),Razer.Close(),Aura.Close());
    }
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
    public object Snapshot()=>new {icue=Corsair.State,chroma=Razer.State,aura=Aura.State,auraStatus=Aura.Status,light=WindowsLight(),fadeMs=FadeMs,followAccent=FollowAccent,followEffects=true,screenActive=Watching && Preview>=0,dynamicEnabled=DynamicEnabled};

    public async Task<int> Manual(string body,bool vendorsOnly,CancellationToken stop=default)
    {
        Ready();
        using var doc=JsonDocument.Parse(body,new(){MaxDepth=4});
        var root=doc.RootElement;
        string? effect=root.TryGetProperty("effect",out var fx) ? fx.GetString() : null;
        bool release=root.TryGetProperty("release",out var rel) && rel.GetBoolean();
        if(effect is not (null or "solid" or "cycle" or "wave" or "accent" or "monitor")) return 400;
        if(effect=="monitor" && !HasVendor) return 404;
        await accentGate.WaitAsync(stop);
        try {
            if(closed) return 503;
            if(release && effect!=null) return 400;
            bool accent=effect=="accent";
            if(accent) {
                var colour=(colours??new UISettings()).GetColorValue(UIColorType.Accent);
                var values=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(body)!;
                values.Remove("effect");
                values["color"]=JsonSerializer.SerializeToElement(new {r=colour.R,g=colour.G,b=colour.B});
                body=JsonSerializer.Serialize(values);
            }
            if(!release) _=new RgbState().Apply(body);
            if(accent!=followAccent && (release || effect!=null || root.TryGetProperty("color",out _))) {
                if(accent) {
                    File.WriteAllText(AccentPath,"1");
                    ListenForAccent(true);
                } else {
                    File.Delete(AccentPath);
                    ListenForAccent(false);
                }
                followAccent=accent;
                lastAccent=-1;
            }
            bool off=root.TryGetProperty("state",out var power) && power.GetString()=="OFF";
            return await ApplyLighting(body,vendorsOnly || release || (!off && effect is "wave" or "cycle" or "monitor"));
        } finally {accentGate.Release();}
    }

    // Windows notifications and manual edits share one start time and fade duration,
    // even if the slider moves while a driver is busy applying the previous frame.
    async Task<int> ApplyLighting(string body,bool vendorsOnly,string? initialAccent=null)
    {
        var fade=new FadeTiming(Environment.TickCount64,FadeMs);
        var sends=new List<Task<int>>();
        foreach(var lamp in new[]{Corsair,Razer,Aura}) {
            if(lamp.State is not {} current) continue;
            string request=current.Controlled ? body : initialAccent??body;
            sends.Add(lamp.Command(request,()=>initialAccent==null || followAccent,fade));
        }
        if(DynamicEnabled && !vendorsOnly) sends.Add(WindowsCommand(body,CancellationToken.None));
        if(sends.Count==0) return 404;
        return (await Task.WhenAll(sends)).All(x=>x==204)?204:409;
    }

    async Task ClearLockHint()
    {
        await Task.Delay(1900);
        await SessionTransition(lighting.Change(session:WindowsSession.Locked(),request:false));
    }
    public async Task<int> Command(string target,string body,bool mirror,CancellationToken stop)
    {
        if(target=="rgb") return await Manual(body,false,stop);
        if(target=="follow_accent") {
            using var doc=JsonDocument.Parse(body,new(){MaxDepth=1});
            var root=doc.RootElement;
            if(root.ValueKind!=JsonValueKind.Object || root.EnumerateObject().Count()!=1 ||
                !root.TryGetProperty("value",out var flag) || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return 400;
            return await SetFollowAccent(flag.GetBoolean(),stop);
        }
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
            await SessionTransition(lighting.Change(request:true));
            return 204;
        }
        if(target is "light" or "icue" or "chroma" or "aura") {
            using var legacy=JsonDocument.Parse(body,new(){MaxDepth=4});
            var fields=legacy.RootElement;
            if(fields.TryGetProperty("effect",out var fx) && fx.GetString() is "monitor" or "accent") return 400;
            if(followAccent && (fields.TryGetProperty("effect",out _) || fields.TryGetProperty("color",out _) || fields.TryGetProperty("release",out _)))
                await SetFollowAccent(false,stop);
        }
        if(target=="light") return await WindowsCommand(body,stop);
        VendorLight? light=target switch {"icue"=>Corsair,"chroma"=>Razer,"aura"=>Aura,_=>null};
        if(light==null) return 404;
        bool Authorized()=>!stop.IsCancellationRequested;
        var fade=new FadeTiming(Environment.TickCount64,FadeMs);
        var result=await light.Command(body,Authorized,fade);
        if(mirror && result is 204 or 409 && Aura.Enabled && (light==Corsair || light==Razer && !Corsair.Enabled) &&
            light.State!=Aura.State) await Aura.Command(body,Authorized,fade);
        return result;
    }
    async Task<int> WindowsCommand(string body,CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try {
            if(!DynamicEnabled) return 404;
            Lighting.Apply(body);
            Signal();
            return 204;
        } finally {gate.Release();}
    }
}
