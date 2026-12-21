using System.Diagnostics;
using Windows.Devices.Enumeration;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
namespace SimpleSyncRGB;

// Lian Li O11 Dynamic Razer Edition. Only the MI_02 interface with
// 91-byte feature reports accepts this volatile 4 x 16 RGB layout.
sealed class O11Wave(SafeFileHandle file):IDisposable
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string path,uint access,uint share,nint sa,uint creation,uint attrs,nint template);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle handle,out nint data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(nint data,[Out]ushort[] caps);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid.dll",SetLastError=true)] static extern bool HidD_SetFeature(SafeFileHandle handle,byte[] report,int length);

    [DllImport("hid.dll")] static extern bool HidD_GetFeature(SafeFileHandle handle,[Out]byte[] report,int length);
    [DllImport("kernel32.dll")] static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes,nint name,uint flags,uint access);
    [DllImport("kernel32.dll")] static extern bool SetWaitableTimer(SafeWaitHandle timer,ref long due,int period,nint callback,nint arg,bool resume);

    public static async Task<O11Wave?> Open()
    {
        var hids=await DeviceInformation.FindAllAsync("System.Devices.InterfaceClassGuid:=\"{4D1E55B2-F16F-11CF-88CB-001111000030}\"");
        var id=hids.FirstOrDefault(h=>h.Id.StartsWith(@"\\?\HID#VID_1532&PID_0F13&MI_02#",StringComparison.OrdinalIgnoreCase))?.Id;
        if(id==null) return null;
        var handle=CreateFile(id,0,3,0,3,0,0);
        if(!handle.IsInvalid && HidD_GetPreparsedData(handle,out var pp)) {
            try {
                var caps=new ushort[64];
                if(HidP_GetCaps(pp,caps)>=0 && caps[0]==2 && caps[1]==1 && caps[4]==91) return new(handle);
            } finally {HidD_FreePreparsedData(pp);}
        }
        handle.Dispose();
        return null;
    }

    // The four packets are interleaved. Each contains six front pixels
    // and five per lower strip, spaced four positions apart. Both lower
    // strips continue from the last front pixel at the same phase.
    internal static int Distance(int row,int col)
    {
        if(col<6) return (5-col)*4+row;
        return 24+((col-6)%5)*4+(3-row);
    }

    internal static byte[] Report(int row,int phase,int level,int? uniform=null)
    {
        if(row is <0 or >4 || phase is <0 or >=Rainbow.Turn || level is <0 or >100)
            throw new ArgumentOutOfRangeException();
        var b=new byte[91];
        // Report ID zero, transaction 0x1F, extended lighting class.
        // Row 4 is the apply command. Both storage fields stay zero.
        b[2]=31;
        b[7]=15;
        if(row==4) {
            b[6]=12; b[8]=2; b[11]=8;
        } else {
            b[6]=53; b[8]=3; b[11]=(byte)row; b[13]=15;
            for(int col=0;col<16;col++) {
                int rgb=Rainbow.Overlay(uniform??0,phase-Distance(row,col)*Rainbow.Turn/44,level);
                int n=14+3*col;
                b[n]=(byte)rgb; b[n+1]=(byte)(rgb>>8); b[n+2]=(byte)(rgb>>16);
            }
        }
        for(int i=3;i<89;i++) b[89]^=b[i];
        return b;
    }
    // Volatile extended matrix static effect. One transaction covers all
    // three strips, even when a game stalls the renderer between USB writes.
    internal static byte[] Solid(int color)
    {
        var b=new byte[91];
        b[2]=31;b[6]=9;b[7]=15;b[8]=2;b[11]=1;b[14]=1;
        b[15]=(byte)color;b[16]=(byte)(color>>8);b[17]=(byte)(color>>16);
        for(int i=3;i<89;i++) b[89]^=b[i];
        return b;
    }

    // VendorLight serializes requests. A single writer owns the case across
    // every effect, so the last wave frame cannot overwrite a new solid colour.
    // Only the settled colour uses the firmware static effect. During a
    // fade the app has already interpolated the colour for this instant.
    internal sealed record Request(int? Uniform,int Level,bool Transition)
    {
        internal bool Static=>Level==0 && !Transition;
        internal readonly TaskCompletionSource<bool> Applied=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    readonly AutoResetEvent changed=new(false);
    volatile Request? current;
    volatile bool stopping,failed;
    Thread? worker;

    public async Task Restore()
    {
        if(current is { } request && !await Paint(request.Uniform,request.Level,true,request.Transition)) throw new IOException();
    }

    public async Task<bool> Paint(int? uniform,int level,bool force=false,bool transition=false)
    {
        if(failed || stopping) return false;
        var request=current;
        if(force || request==null || request.Uniform!=uniform || request.Level!=level || request.Transition!=transition) {
            current=request=new(uniform,level,transition);
            if(worker==null) {
                worker=new Thread(Render){IsBackground=true,Name="DeskLink O11D"};
                worker.Start();
            } else changed.Set();
        }
        try {return await request.Applied.Task.WaitAsync(TimeSpan.FromSeconds(2));}
        catch(TimeoutException) {return false;}
    }

    public Task Check()
    {
        if(failed) throw new IOException();
        return Task.CompletedTask;
    }

    // This is the last acknowledged command, not a physical LED sensor.
    // Ignore unrelated device traffic and identical writes from other apps.
    internal static bool Displaced(ReadOnlySpan<byte> ack,int color)
    {
        if(ack.Length!=91 || ack[1]!=2 || ack[7]!=15) return false;
        if(ack[8]==2) {
            if(ack[11]==1 && ack[6]==9 && ack[14]==1)
                return (ack[15]|ack[16]<<8|ack[17]<<16)!=color;
            return ack[11]!=8;
        }
        if(ack[8]!=3 || ack[11]>3 || ack[12]>ack[13] || ack[13]>15) return false;
        for(int n=14;n<=14+3*(ack[13]-ack[12]);n+=3)
            if((ack[n]|ack[n+1]<<8|ack[n+2]<<16)!=color) return true;
        return false;
    }

    // Use a private timer only while updating the case. Do not change the
    // system timer resolution or busy-wait on the shared lighting clock.
    void Render()
    {
        try {
            using var timer=new EventWaitHandle(false,EventResetMode.AutoReset);
            timer.SafeWaitHandle=CreateWaitableTimerExW(0,0,2,0x100002);
            void Wait(long microseconds)
            {
                long due=-10*microseconds;
                if(!SetWaitableTimer(timer.SafeWaitHandle,ref due,0,0,0,false) || !timer.WaitOne(1000))
                    throw new IOException();
            }
            var reply=new byte[91];
            var clock=Stopwatch.StartNew();
            long origin=Environment.TickCount64%6000*1000;
            long next=0;
            int failures=0;
            bool active=false;
            bool? staticSupported=null;
            bool Send(byte[] report)
            {
                for(int attempt=0;attempt<4;attempt++) {
                    if(!HidD_SetFeature(file,report,91)) throw new IOException();
                    Wait(1600);
                    reply[0]=0;
                    if(HidD_GetFeature(file,reply,91) && reply[1]==2 && reply[7]==15 &&
                        reply[8]==report[8] && reply[11]==report[11] &&
                        (report[8]!=2 || report[11]!=1 || reply.AsSpan(14,4).SequenceEqual(report.AsSpan(14,4))))
                        return true;
                }
                return false;
            }
            while(!stopping) {
                var request=current!;
                long now=clock.Elapsed.Ticks/10;
                int phase=(int)((origin+now)%6000000*Rainbow.Turn/6000000);
                int level=request.Level;
                bool complete=true;
                bool solid=request.Static && staticSupported!=false;
                if(solid) {
                    solid=Send(Solid(request.Uniform??0));
                    active=false;
                    // Once supported, never switch back to interleaved rows on
                    // a late acknowledgement. Retry the complete colour instead.
                    if(solid) staticSupported=true;
                    else if(staticSupported==true) complete=false;
                    else staticSupported=false;
                }
                // Stay in custom mode between frames. Re-selecting it for
                // every frame can interrupt the case's visible output.
                if(complete && !solid) {
                    for(int row=0;row<(active ? 4 : 5);row++) {
                        if(stopping) return;
                        if(!Send(Report(row,phase,level,request.Uniform))) {complete=false;break;}
                    }
                }
                if(complete) {
                    active=!solid;
                    request.Applied.TrySetResult(true);
                    if(request.Level==0) {
                        failures=0;
                        // The Chroma session holds ownership. Check for a lost
                        // device or displaced frame without resending the colour.
                        int misses=0;
                        while(!stopping && ReferenceEquals(request,current)) {
                            if(changed.WaitOne(1000)) continue;
                            if(stopping || !ReferenceEquals(request,current)) break;
                            reply[0]=0;
                            if(!HidD_GetFeature(file,reply,91)) {
                                if(++misses>=3) throw new IOException();
                                continue;
                            }
                            misses=0;
                            if(!Displaced(reply,request.Uniform??0) &&
                                !(solid && reply[1]==2 && reply[7]==15 && reply[8]==2 && reply[11]==8)) continue;
                            if(reply[8]==3 && reply[11]<3) Wait(10000);
                            if(reply[8]==2) active=false;
                            break;
                        }
                        next=clock.Elapsed.Ticks/10;
                        continue;
                    }
                }
                failures=complete ? 0 : failures+1;
                if(failures>=5) throw new IOException();
                // Skip missed deadlines instead of bursting queued frames.
                next+=16667;
                long remaining=next-clock.Elapsed.Ticks/10;
                if(remaining>0) Wait(remaining);
                else next=clock.Elapsed.Ticks/10;
            }
        }
        catch {failed=true;}
        finally {
            failed=true;
            current?.Applied.TrySetResult(false);
            file.Dispose();
        }
    }

    public void Dispose()
    {
        stopping=true;
        if(worker==null) file.Dispose();
        else {
            changed.Set();
            if(!worker.Join(250)) return;
        }
        changed.Dispose();
    }
}
