using System.Text.Json;

namespace SimpleSyncRGB;

sealed record RgbState(bool Enabled=false,int Level=100,int R=255,int G=255,int B=255,bool Controlled=false,string Effect="solid")
{
    internal bool Animated=>Enabled && Level>0 && Effect is "cycle" or "wave";
    public int Color {
        get {
            int Scale(int channel)=>Enabled ? (channel*Level+50)/100 : 0;
            return Scale(R) | Scale(G)<<8 | Scale(B)<<16;
        }
    }

    public RgbState Apply(string payload)
    {
        var values=Lighting.Parse(payload);
        using var doc=JsonDocument.Parse(payload);
        string effect=doc.RootElement.TryGetProperty("effect",out var item)
            ? item.GetString() ?? throw new JsonException() : values.ContainsKey("Color") ? "solid" : Effect;
        if(effect is not ("solid" or "cycle" or "wave" or "monitor")) throw new JsonException();
        var color=values.GetValueOrDefault("Color",R | G<<8 | B<<16);
        return new(values.GetValueOrDefault("AmbientLightingEnabled",Enabled?1:0)!=0,
            values.GetValueOrDefault("Brightness",Level),color&255,color>>8&255,color>>16&255,true,effect);
    }
}

// A frame is a uniform RGB contribution plus a spatial wave. Blending
// these components keeps the wave moving even if a fade is interrupted.
readonly record struct LightFrame(int Color,int Wave)
{
    internal static LightFrame Target(RgbState state,long now)
    {
        if(!state.Animated) return new(state.Color,0);
        return state.Effect=="wave" ? new(0,state.Level)
            : new(Rainbow.Color((int)(now%18000)*Rainbow.Turn/18000,state.Level),0);
    }

    internal LightFrame Blend(LightFrame to,double progress)
    {
        var x=Math.Clamp(progress,0,1);
        var t=x*x*(3-2*x);
        int Mix(int a,int b)=>(int)Math.Round(a+(b-a)*t);
        int a=Color,b=to.Color;
        return new(Mix(a&255,b&255) | Mix(a>>8&255,b>>8&255)<<8 | Mix(a>>16,b>>16)<<16,
            Mix(Wave,to.Wave));
    }
}

readonly record struct FadeTiming(long Start,int Duration);

sealed class VendorLight(string flag,IRgbDriver driver,Action signal,Task? startup=null,int fadeMs=750,Func<int>? readFade=null)
{
    public RgbDevices? Devices {get;}=LoadDevices(driver,flag);
    static RgbDevices? LoadDevices(IRgbDriver driver,string flag)
    {
        if(driver is not IDeviceDriver owner) return null;
        owner.Devices.Open(flag+".devices.json");
        return owner.Devices;
    }

    public async Task Rescan()
    {
        await gate.WaitAsync();
        try {
            if(!enabled || monitor==null || suspended) return;
            if(driver is Chroma chroma) {
                chroma.Invalidate();
                try {await chroma.Check();return;} catch {}
            }
            if(driver is Icue icue) icue.RescanAfterSleep();
            else await driver.Release();
            ResetOutput();
            appliedRevision=null;
            retryAt=0;
            await RefreshDriver();
        } finally {gate.Release();}
    }

    public async Task SelectDevice(RgbDevice? device=null,bool on=false)
    {
        await gate.WaitAsync();
        try {
            if(device!=null) Devices!.Set(device,on);
            if(!enabled || monitor==null || appliedRevision==null) return;
            try {await Write(suspended?default:shown,Environment.TickCount64);}
            catch {
                if(driver is not IReconnectableRgb) try {await driver.Release();} catch {}
                Waiting();
            }
        } finally {gate.Release();}
    }

    readonly SemaphoreSlim gate=new(1);
    volatile bool enabled=File.Exists(flag);
    volatile RgbState state=new();
    volatile string? error;
    CancellationTokenSource? monitor;
    int? appliedRevision;
    long retryAt;
    long lastAuraFailure;
    long restoreDeadline;
    LightFrame shown,from;
    long? lastFadeTick;
    int screen=-1;
    long nextStatic;
    int duration,elapsed;
    int FadeTime=>readFade?.Invoke()??fadeMs;
    bool fading,scheduled,suspended,holdBlack;

    // The enabled marker doubles as the per-user RGB preference. A plain
    // "1" from older versions means enabled but under vendor control.
    static readonly JsonSerializerOptions SavedFields=new(){IgnoreReadOnlyProperties=true};
    async Task SaveOverride(RgbState? target)
    {
        string temp=flag+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            File.WriteAllText(temp,target==null ? "1" : JsonSerializer.Serialize(target,SavedFields));
            // A just-created opt-in file can still be open briefly in Windows.
            for(int attempt=0;;attempt++) {
                try {File.Move(temp,flag,true);break;}
                catch(Exception ex) when(attempt<3 && (ex is IOException or UnauthorizedAccessException) && File.Exists(flag)) {
                    await Task.Delay(25<<attempt);
                }
            }
        }
        finally {if(File.Exists(temp)) File.Delete(temp);}
    }

    public async Task Resume()
    {
        if(!enabled) return;
        await gate.WaitAsync();
        try {
            if(!enabled || monitor!=null || new FileInfo(flag).Length is <=1 or >1024) return;
            var saved=JsonSerializer.Deserialize<RgbState>(File.ReadAllBytes(flag));
            if(saved is not {Controlled:true,Effect:"solid" or "cycle" or "wave" or "monitor",Level:>=0 and <=100,R:>=0 and <=255,G:>=0 and <=255,B:>=0 and <=255})
                return;
            // Never block the API or the driver gate waiting for Home Assistant.
            // A new command supersedes the saved colour immediately.
            Track(saved,null);
            restoreDeadline=Environment.TickCount64+20000;
            Waiting();
        }
        catch(Exception ex) when(ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error="Could not read saved colour · Set PC RGB to retry";
        }
        finally {gate.Release();}
    }

    void Track(RgbState target,int? revision)
    {
        if(revision==null) ResetOutput();
        state=target;
        restoreDeadline=0;
        appliedRevision=revision;
        retryAt=0;
        error=null;
        if(monitor==null) {
            monitor=new();
            _=MonitorSession(monitor.Token);
        }
    }

    void Waiting()
    {
        string message=driver switch {
            IReconnectableRgb=>"Waiting for iCUE · Check SDK access and Memory Mode",
            AuraDriver=>"Waiting for ASUS · Select Static, Single in Aura Sync",
            _=>"Waiting for Razer · Check Chroma Apps"
        };
        appliedRevision=null;
        ResetOutput();
        if(error==message) return;
        error=message;
        signal();
    }

    // One timer across vendors, no timer when idle. Slow drivers skip frames.
    static readonly object ClockLock=new();
    static readonly HashSet<VendorLight> Active=[];
    static VendorLight[] running=[];
    static int slowTick;
    static readonly System.Threading.Timer Clock=new(t=>{
        long now=Environment.TickCount64;
        bool regular=(Interlocked.Increment(ref slowTick)&1)==0;
        foreach(var lamp in Volatile.Read(ref running))
            if(regular || Volatile.Read(ref lamp.fading)) _=lamp.Frame(now);
    },null,Timeout.Infinite,Timeout.Infinite);

    void Animate(bool active)
    {
        if(scheduled==active) return;
        scheduled=active;
        lock(ClockLock) {
            if(active) {
                if(Active.Add(this) && Active.Count==1) Clock.Change(25,25);
            } else if(Active.Remove(this) && Active.Count==0) Clock.Change(Timeout.Infinite,Timeout.Infinite);
            Volatile.Write(ref running,Active.ToArray());
        }
    }

    void ResetOutput()
    {
        fading=false;
        screen=-1;
        shown=default;
        lastFadeTick=null;
        Animate(false);
    }

    async Task Write(LightFrame frame,long now,bool transition=false)
    {
        if(frame.Wave>0) await driver.Mix(frame.Color,(int)(now%6000)*Rainbow.Turn/6000,frame.Wave);
        else if(transition) await driver.Transition(frame.Color);
        else await driver.Set(frame.Color);
        shown=frame;
    }

    internal bool Watching=>enabled && state is {Enabled:true,Level:>0,Effect:"monitor"};

    LightFrame Destination(RgbState target,long now)
    {
        if(target.Effect!="monitor" || !target.Enabled) return LightFrame.Target(target,now);
        if(screen<0) return shown;
        int Scale(int shift)=>(((screen>>shift&255)*target.Level+50)/100)<<shift;
        return new(Scale(0)|Scale(8)|Scale(16),0);
    }

    // A live sample never changes saved RGB, publishes state or acquires a busy driver.
    internal void Sample(int rgb,long now)
    {
        if(!Watching || !gate.Wait(0)) return;
        try {
            if(!Watching || suspended || screen==rgb) return;
            if(driver is AuraDriver {Static:true}) {
                if(now<nextStatic) return;
                nextStatic=now+1000;
            }
            screen=rgb;
            if(appliedRevision==null || monitor==null) return;
            from=shown;
            elapsed=0;
            duration=160;
            lastFadeTick=now;
            fading=from!=Destination(state,now);
            Animate(fading);
        } finally {gate.Release();}
    }

    async Task Begin(RgbState target,bool reconnect,FadeTiming? timing=null)
    {
        long now=Environment.TickCount64;
        if(reconnect) shown=default;
        if(target.Effect!="monitor" || !target.Enabled || !Watching) screen=-1;
        from=shown;
        var end=Destination(target,now);
        // Keep this transition on its original curve if the slider changes mid-fade.
        duration=target is {Effect:"monitor",Enabled:true} ? 160 : timing?.Duration??FadeTime;
        fading=duration>0 && from!=end && driver is not AuraDriver {Static:true};
        if(!fading) {
            await Write(end,now);
        } else if(reconnect) {
            // Establish the SDK connection with black before starting the clock.
            await Write(default,now);
        }
        elapsed=0;
        lastFadeTick=driver is AuraDriver {Streaming:false} ? null :
            reconnect ? Environment.TickCount64 : timing?.Start??now;
        Animate(fading || target.Animated);
    }

    async Task Frame(long now)
    {
        if(!gate.Wait(0)) return;
        try {
            if(suspended || Environment.TickCount64-now>=50 || (!fading && !state.Animated) || monitor==null || appliedRevision==null ||
                driver is IReconnectableRgb sdk && (!sdk.Online || sdk.Revision!=appliedRevision)) return;
            var end=Destination(state,now);
            if(driver is AuraDriver {Streaming:false} aura) {
                if(!aura.Static) return;
                // The static fallback reloads an XML effect, so send only the endpoint.
                if(fading) await Write(end,now);
                fading=false;
                Animate(false);
                return;
            }
            if(fading) {
                // Do not overwrite a queued direct Aura frame while the pipe is busy.
                if(driver is AuraDriver {FramePending:true}) return;
                // Timer callbacks can overlap. Ignore late callbacks and cap the
                // time charged for a busy SDK, slow disk or delayed first frame.
                long step=now-(lastFadeTick??now);
                if(step<0) return;
                lastFadeTick=now;
                elapsed+=(int)Math.Min(step,Math.Clamp(duration/3,25,50));
                double progress=elapsed/(double)duration;
                if(progress<1) {
                    await Write(from.Blend(end,progress),now,transition:true);
                    return;
                }
                fading=false;
                Animate(state.Animated);
            }
            await Write(end,now);
        }
        catch {
            if(driver is not IReconnectableRgb) try {await driver.Release();} catch {}
            Waiting();
        }
        finally {gate.Release();}
    }

    async Task RefreshDriver()
    {
        if(suspended && !holdBlack) return;
        // Keep Chroma heartbeats and device recovery alive on the lock screen.
        // A reconnect may only render black until Windows unlocks.
        var target=suspended ? state with {Enabled=false} : state;
        if(!suspended && startup is {IsCompleted:false} && Environment.TickCount64<restoreDeadline) return;
        if(driver is not IReconnectableRgb sdk) {
            if(Environment.TickCount64<retryAt) return;
            try {
                // Reopen only the ASUS pipe. A fresh session calls SwitchMode
                // again. Keep the requested colour, selections and lock state.
                if(appliedRevision!=null && driver is AuraDriver aura && aura.ProfileReplaced()) {
                    await aura.Release();
                    ResetOutput();
                    appliedRevision=null;
                }
                if(appliedRevision==null) {
                    await Begin(target,true);
                    appliedRevision=0;
                    error=null;
                    signal();
                } else {
                    await driver.Check();
                    // Static Aura pauses the animation timer. Resume at the
                    // current phase when recovery promotes it to direct mode.
                    if(driver is AuraDriver {Streaming:true} && target.Animated && !scheduled)
                        Animate(true);
                    // A live service PID does not mean the pipe or device still
                    // has our colour. Reassert the current endpoint through the
                    // existing SDK session. Never restart a fade or a wave here.
                    if(driver.RefreshSolid && !fading && !target.Animated) {
                        long now=Environment.TickCount64;
                        await Write(Destination(target,now),now);
                    }
                }
            }
            catch {
                try {await driver.Release();} catch {}
                Waiting();
                if(driver is AuraDriver) {
                    long now=Environment.TickCount64;
                    // Recover a broken session promptly. Back off repeated scans,
                    // which can compete with Corsair for the RAM controller.
                    if(lastAuraFailure!=0 && now-lastAuraFailure<60000) retryAt=now+30000;
                    lastAuraFailure=now;
                }
            }
            return;
        }
        // The iCUE SDK reconnects itself. A new session can be fully online
        // between two ticks, and its device list can still be populating.
        // On cold startup we must start the SDK before it can signal Online.
        if(sdk.Listening && !sdk.Online) {Waiting();retryAt=0;return;}
        int revision=sdk.Revision;
        if(appliedRevision==revision || Environment.TickCount64<retryAt) return;
        try {await Begin(target,true);}
        catch {
            Waiting();
            retryAt=Environment.TickCount64+4000;
            return;
        }
        appliedRevision=sdk.Revision;
        error=null;
        signal();
    }
#if TESTING
    internal async Task Tick()
    {
        await gate.WaitAsync();
        try {if(monitor!=null) await RefreshDriver();}
        finally {gate.Release();}
    }
#endif
    public bool Enabled=>enabled;
    public RgbState? State=>enabled ? state : null;
    public string Status=>!enabled ? "Off · Leave lighting to other apps" :
        error ?? (driver is AuraDriver aura && state.Controlled ? aura.Status+" · " : driver is Chroma {DirectCase:true} ? "O11D · " : "") + (!state.Controlled ? "Ready · Vendor profile" :

        Watching ? $"Monitor · {state.Level}%" :
        state.Animated ? $"Rainbow {state.Effect} · {state.Level}%" :
        state.Enabled ? $"Solid · #{state.R:X2}{state.G:X2}{state.B:X2} · {state.Level}%" : "LEDs off · Controlled by SimpleSyncRGB");

    public async Task Enable(bool value)
    {
        await gate.WaitAsync();
        try
        {
            if(value) {
                Directory.CreateDirectory(Path.GetDirectoryName(flag)!);
                File.WriteAllText(flag,"1");
            } else File.Delete(flag);
            enabled=value;
            if(!value) await Release();
            signal();
        }
        finally {gate.Release();}
    }

    // Black is temporary. Never persist it or publish it as a light change.
    public async Task Suspend(bool locked=false)
    {
        await gate.WaitAsync();
        try {
            holdBlack=locked;
            if(suspended) return;
            suspended=true;
            Animate(false);
            if(monitor==null) return;
            await FadeOut(400);
            if(shown!=default || appliedRevision==null || driver is AuraDriver {Streaming:false})
                try {await Write(default,Environment.TickCount64);} catch {}
            appliedRevision=null;
            ResetOutput();
        } finally {gate.Release();}
    }

    public async Task PrepareWake()
    {
        await gate.WaitAsync();
        try {
            if(!suspended || monitor==null) return;
            retryAt=0;
            // Ending the Aura pipe drops stale COM objects in the helper.
            // Keep live iCUE and Chroma ownership to avoid a profile flash.
            if(driver is AuraDriver) await driver.Release();
            if(driver is Chroma chroma) await chroma.Reopen();
            if(driver is Icue icue) icue.RescanAfterSleep();
            await Write(default,Environment.TickCount64);
            if(driver is AuraDriver aura) {
                for(int i=0;i<50 && !aura.Streaming && !aura.Static;i++) {
                    await aura.Check();
                    await Task.Delay(50);
                }
            }
        } catch {
            if(driver is not IReconnectableRgb) try {await driver.Release();} catch {}
            Waiting();
        } finally {gate.Release();}
    }

    public async Task Wake()
    {
        await gate.WaitAsync();
        try {
            if(!suspended) return;
            suspended=holdBlack=false;
            appliedRevision=null;
            retryAt=0;
            if(monitor!=null) await RefreshDriver();
        } finally {gate.Release();}
    }

    async Task FadeOut(int? limit=null)
    {
        int length=Math.Min(limit??750,FadeTime);
        if(appliedRevision==null || length==0 || shown==default || driver is AuraDriver {Streaming:false}) return;
        var start=Environment.TickCount64;
        var source=shown;
        try {
            while(true) {
                long now=Environment.TickCount64;
                double progress=(now-start)/(double)length;
                await Write(source.Blend(default,progress),now,transition:progress<1);
                if(progress>=1) return;
                await Task.Delay(20);
            }
        } catch { /* Always release the SDK even after a device disconnect. */ }
    }

    async Task Release()
    {
        ResetOutput();
        appliedRevision=null;
        monitor?.Cancel();
        monitor?.Dispose();
        monitor=null;
        try {await driver.Release();} catch { }
        state=state with {Enabled=false,Controlled=false,Effect="solid"};
        error=null;
    }

    async Task MonitorSession(CancellationToken stop)
    {
        try {
            using var timer=new PeriodicTimer(TimeSpan.FromSeconds(driver is IReconnectableRgb ? 1 : driver is Chroma ? 2 : 5));
            while(await timer.WaitForNextTickAsync(stop))
            {
                await gate.WaitAsync(stop);
                try {
                    if(stop.IsCancellationRequested) return;
                    await RefreshDriver();
                }
                catch {Waiting();}
                finally {gate.Release();}
            }
        }
        catch(OperationCanceledException) {}
    }

    public async Task<int> Command(string payload,Func<bool> authorized,FadeTiming? timing=null)
    {
        timing??=new FadeTiming(Environment.TickCount64,FadeTime);
        if(!await gate.WaitAsync(1000)) return 503;
        try
        {
            if(!authorized()) return 403;
            if(!enabled) return 404;
            using var doc=JsonDocument.Parse(payload,new(){MaxDepth=4});
            if(doc.RootElement.TryGetProperty("release",out var release) && release.GetBoolean())
            {
                await SaveOverride(null);
                await FadeOut();
                await Release();
            }
            else
            {
                var target=state.Apply(payload);
                if(target==state && suspended) return 204;
                if(target==state && driver is AuraDriver && appliedRevision!=null && (fading || target.Animated)) return 204;
                if(target!=state) await SaveOverride(target);
                if(suspended) {
                    Track(target,appliedRevision);
                    signal();
                    return 204;
                }
                var sdk=driver as IReconnectableRgb;
                int revision=sdk?.Revision ?? 0;
                try {
                    bool reconnect=appliedRevision!=revision || monitor==null;
                    if(target==state && fading && !reconnect) return 204;
                    await Begin(target,reconnect,timing);
                    Track(target,sdk?.Revision ?? revision);
                }
                catch {
                    if(sdk==null) try {await driver.Release();} catch {}
                    // Keep the newest command, including OFF, through an outage.
                    Track(target,null);
                    Waiting();
                    return 409;
                }
            }
            signal();
            return 204;
        }
        finally {gate.Release();}
    }

    public async Task Close()
    {
        await gate.WaitAsync();
        try {await Release();}
        finally {gate.Release();}
    }
}
