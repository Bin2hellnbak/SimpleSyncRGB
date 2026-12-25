// Separate x86 .NET Framework service. No network, profile parser or tray code.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
#if !TESTING
using System.ServiceProcess;
using Microsoft.Win32;

sealed class AuraHost : ServiceBase
{
    const string ServiceId="DeskLinkAura";
    const string Pipe="DeskLink.Aura.RGB.4";
    const string ClassId="{05921124-5057-483E-A037-E9497B523590}";
    static readonly string Owner=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"owner.sid");
    readonly object gate=new object();
    volatile bool stopping;
    Thread thread;
    NamedPipeServerStream endpoint;
    readonly AuraDeadline deadline=new AuraDeadline();
    Timer watchdog;

    [DllImport("kernel32.dll")] static extern bool SetDefaultDllDirectories(uint flags);
    [DllImport("kernel32.dll")] static extern bool QueryUnbiasedInterruptTime(out long ticks);

    // Unbiased time excludes sleep. Only time vendor calls, never time
    // waiting for a tray command or a client reading its reply.
    static long AwakeMs()
    {
        long ticks;
        return QueryUnbiasedInterruptTime(out ticks) ? ticks/10000 : 0;
    }
    void InSdk(bool active)
    {
        deadline.Set(active ? AwakeMs() : 0);
    }
    void CheckSdk(object state)
    {
        // A hung in-process COM call cannot be cancelled by closing its pipe.
        // Windows recovery restarts only this dedicated service with backoff.
        if(!stopping && deadline.Expired(AwakeMs()) && !stopping)
            Process.GetCurrentProcess().Kill();
    }

    public static void Main(string[] args)
    {
        // Only the separate, elevated installer runs this branch.
        if(args.Length==1 && args[0]=="--owner") {
            var user=WindowsIdentity.GetCurrent();
            if(!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)) throw new UnauthorizedAccessException();
            File.WriteAllText(Owner,user.User.Value);
            return;
        }
        if(!WindowsIdentity.GetCurrent().IsSystem || !SetDefaultDllDirectories(0x1000)) return;
        Run(new AuraHost {ServiceName=ServiceId,AutoLog=false,CanShutdown=true});
    }

    protected override void OnStart(string[] args)
    {
        var owner=new SecurityIdentifier(File.ReadAllText(Owner));
        if(!owner.IsAccountSid()) throw new UnauthorizedAccessException();
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,
            PipeAccessRights.FullControl,AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(owner,PipeAccessRights.ReadWrite,AccessControlType.Allow));
        thread=new Thread(()=>Serve(acl)){IsBackground=true};
        watchdog=new Timer(CheckSdk,null,5000,5000);
        thread.Start();
    }

    protected override void OnStop()
    {
        lock(gate) {
            stopping=true;
            if(watchdog!=null) watchdog.Dispose();
            if(endpoint!=null) endpoint.Dispose();
        }
        thread.Join(3000);
    }
    protected override void OnShutdown(){OnStop();}

    void Serve(PipeSecurity acl)
    {
        while(!stopping) {
            try {
                using(var server=new NamedPipeServerStream(Pipe,PipeDirection.InOut,1,
                    PipeTransmissionMode.Byte,PipeOptions.Asynchronous,128,128,acl)) {
                    lock(gate) {
                        if(stopping) return;
                        endpoint=server;
                    }
                    server.WaitForConnection();
                    RunSession(server);
                }
            } catch(Exception) {
                if(!stopping) Thread.Sleep(1000);
            } finally {lock(gate){endpoint=null;}}
        }
    }

    // Read a fixed greeting, then only fixed-size RGB frames with a selection
    // bitmap. Indices always refer to this connection's own inventory.
    void RunSession(NamedPipeServerStream stream)
    {
        dynamic sdk=null;
        var input=new BinaryReader(stream);
        var output=new BinaryWriter(stream);
        try {
            try {if(input.ReadUInt32()!=0x34424C44u) return;} catch(EndOfStreamException){return;}
            string expected=Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432"),
                "ASUS","AuraSDK","AuraSdk_x86.dll");
            string registered=Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\"+
                ClassId+@"\InprocServer32","",null) as string;
            if(!String.Equals(registered,expected,StringComparison.OrdinalIgnoreCase) ||
               !File.Exists(expected)) return;
            InSdk(true);
            sdk=Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(ClassId),true));
            AuraFrames.Run(input,output,(object)sdk,()=>stopping,InSdk);
        } finally {
            try {
                if(sdk!=null) {
                    InSdk(true);
                    Marshal.FinalReleaseComObject(sdk);
                }
            } finally {InSdk(false);}
        }
    }
}
#endif

sealed class AuraDeadline
{
    long started;
    internal void Set(long now) {Interlocked.Exchange(ref started,now);}
    internal bool Expired(long now)
    {
        long stamp=Interlocked.Read(ref started);
        return stamp>0 && now-stamp>=60000 && Interlocked.CompareExchange(ref started,0,stamp)==stamp;
    }
}

static class AuraFrames
{
    sealed class Target
    {
        public dynamic Device=new object();
        public uint Kind;
        public string Name=String.Empty;
        public readonly List<dynamic> Lights=new List<dynamic>();
        public int Width;
        public bool Active;
    }

    internal static void Run(BinaryReader input,BinaryWriter output,dynamic sdk,Func<bool> stopping,Action<bool> busy)
    {
        bool owned=false;
        var devices=new List<Target>();
        try {
            busy(true);
            foreach(dynamic device in sdk.Enumerate(0u)) {
                if(stopping() || devices.Count>=64) break;
                try {
                    uint kind=(uint)device.Type;
                    int count=(int)device.Lights.Count;
                    if(kind==0 || count<1 || count>2048) continue;
                    var t=new Target {Device=device,Kind=kind,Name=""};
                    try {t.Name=(string)device.Name??"";} catch {}
                    try {
                        int w=(int)device.Width,h=(int)device.Height;
                        if(w>1 && h>1 && w<=count && h<=count && (long)w*h==count) t.Width=w;
                    } catch {}
                    foreach(dynamic led in device.Lights) {
                        if(t.Lights.Count>=count) break;
                        t.Lights.Add(led);
                    }
                    if(t.Lights.Count==count) devices.Add(t);
                } catch { /* An unsupported device must not hide the others. */ }
            }
            busy(false);
            output.Write((byte)devices.Count);
            foreach(var target in devices) {
                var name=System.Text.Encoding.UTF8.GetBytes(target.Name.Substring(0,Math.Min(60,target.Name.Length)));
                output.Write(target.Kind);
                output.Write((ushort)target.Lights.Count);
                output.Write((byte)name.Length);
                output.Write(name);
            }
            output.Flush();
            if(devices.Count==0) return;
            while(!stopping()) {
                byte[] rgb=input.ReadBytes(14);
                if(rgb.Length!=14) return;
                int phase=rgb[3] | rgb[4]<<8;
                if(phase>=SimpleSyncRGB.Rainbow.Turn || rgb[5]>100) return;
                ulong mask=BitConverter.ToUInt64(rgb,6);
                if(devices.Count<64 && (mask>>devices.Count)!=0) return;
                busy(true);
                if(!owned && mask!=0) {sdk.SwitchMode();owned=true;}
                int color=rgb[0] | rgb[1]<<8 | rgb[2]<<16;
                ulong applied=0;
                for(int i=0;i<devices.Count;i++) {
                    var target=devices[i];
                    bool enabled=(mask&(1UL<<i))!=0;
                    if(!enabled && !target.Active) continue;
                    try {
                        int size=target.Width>0?target.Width:target.Lights.Count;
                        for(int j=0;j<target.Lights.Count;j++)
                            target.Lights[j].Color=enabled?(uint)SimpleSyncRGB.Rainbow.Overlay(color,phase-(j%size)*SimpleSyncRGB.Rainbow.Turn/size,rgb[5]):0u;
                        target.Device.Apply();
                        target.Active=enabled;
                        if(enabled) applied|=1UL<<i;
                    } catch { /* Return the successful subset. */ }
                }
                if(owned && mask==0) {sdk.ReleaseControl(0u);owned=false;}
                busy(false);
                output.Write(applied);
                output.Flush();
            }
        } finally {
            if(owned) try {
                busy(true);
                sdk.ReleaseControl(0u);
            } catch {}
            busy(false);
        }
    }
}
