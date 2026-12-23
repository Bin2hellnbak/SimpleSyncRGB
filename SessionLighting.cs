using System.Runtime.InteropServices;
namespace SimpleSyncRGB;
static class WindowsSession
{
    public static readonly int Id=System.Diagnostics.Process.GetCurrentProcess().SessionId;
    [DllImport("wtsapi32.dll",ExactSpelling=true)]
    static extern bool WTSQuerySessionInformationW(nint server,int session,int type,out nint data,out int size);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(nint data);

    // WTSInfoEx level 1. The union following Level has 8-byte alignment.
    [StructLayout(LayoutKind.Explicit,Size=20)]
    struct SessionHeader
    {
        [FieldOffset(0)] public int Level;
        [FieldOffset(8)] public int SessionId;
        [FieldOffset(12)] public int Connection;
        [FieldOffset(16)] public int Flags;
    }

    public static bool? Locked()
    {
        if(!WTSQuerySessionInformationW(0,Id,25,out var data,out var size)) return null;
        try {
            if(size<Marshal.SizeOf<SessionHeader>()) return null;
            var info=Marshal.PtrToStructure<SessionHeader>(data);
            if(info.Level!=1 || info.SessionId!=Id) return null;
            return info.Flags switch {0=>true,1=>false,_=>null};
        } finally {WTSFreeMemory(data);}
    }
}

// Serialize overlapping session and power notifications. Recheck the desired
// state after slow device work so an intervening lock wins over a resume.
sealed class SessionLighting(Func<bool?> readLock,params VendorLight[] lamps)
{
    readonly object gate=new();
    bool locked,asleep,locking;
    Task pending=Task.CompletedTask;
    public bool Dark {get {lock(gate) return locked || asleep || locking;}}
    public Task Current {get {lock(gate) return pending;}}

    public Task Change(bool? session=null,bool? sleep=null,bool? request=null)
    {
        lock(gate) {
            bool wasDark=locked || asleep || locking;
            bool resume=asleep && sleep==false;
            bool suspend=!asleep && sleep==true;
            locked=session??locked;
            asleep=sleep??asleep;
            locking=request??locking;
            bool dark=locked || asleep || locking;
            if(!resume && !suspend && wasDark==dark) return pending;
            var previous=pending;
            return pending=Task.Run(async ()=>{
                try {await previous;} catch {}
                if(resume) {
                    await Task.Delay(650);
                    lock(gate) {
                        if(asleep) return;
                        // The automatic resume can precede the lock notification.
                        if(readLock()==true) locked=true;
                    }
                    try {
                        await Task.WhenAll(lamps.Select(lamp=>lamp.PrepareWake())).WaitAsync(TimeSpan.FromSeconds(4));
                    } catch { /* Recover slow devices independently. */ }
                }
                bool sleeping,black;
                lock(gate) {
                    sleeping=asleep;
                    black=sleeping || locked || locking;
                }
                await Task.WhenAll(lamps.Select(lamp=>black ? lamp.Suspend(!sleeping) : lamp.Wake()));
            });
        }
    }
}
