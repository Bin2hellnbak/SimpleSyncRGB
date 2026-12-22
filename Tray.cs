using System.Runtime.InteropServices;
namespace SimpleSyncRGB;

sealed class Tray : IDisposable
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct IconData
    {
        public int size;
        public nint handle;
        public uint id,flags,callback;
        public nint icon;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=64)] public string tip;
    }
    delegate nint Proc(nint h,uint m,nint w,nint l,nuint id,nuint data);
    [DllImport("comctl32")] static extern bool SetWindowSubclass(nint h,Proc proc,nuint id,nuint data);
    [DllImport("comctl32")] static extern nint DefSubclassProc(nint h,uint m,nint w,nint l);
    [DllImport("shell32",CharSet=CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint command,ref IconData data);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32")] static extern bool PostMessage(nint h,uint m,nint w,nint l);
    [DllImport("user32")] public static extern uint GetDpiForWindow(nint h);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern nint LoadImage(nint instance,string path,uint type,int cx,int cy,uint flags);
    [DllImport("user32")] static extern bool DestroyIcon(nint icon);
    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int x,y; }
    [DllImport("user32")] static extern bool GetCursorPos(out Point position);
    [DllImport("user32")] static extern nint CreatePopupMenu();
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern bool AppendMenu(nint menu,uint flags,nuint command,string text);
    [DllImport("user32")] static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] static extern uint TrackPopupMenuEx(nint menu,uint flags,int x,int y,nint owner,nint parameters);
    [DllImport("user32")] static extern bool DestroyMenu(nint menu);
    [DllImport("comctl32")] static extern bool RemoveWindowSubclass(nint hwnd,Proc callback,nuint id);

    static uint ShowMenu(nint hwnd,TrayPower? power)
    {
        if(!GetCursorPos(out var point)) return 0;
        var menu=CreatePopupMenu();
        if(menu==0) return 0;
        try
        {
            AppendMenu(menu,0,1,"Open app");
            if(power is {} action) AppendMenu(menu,0,3,action.Label);
            AppendMenu(menu,0,2,"Exit");
            // Foreground ownership lets Windows dismiss the menu on an outside click.
            SetForegroundWindow(hwnd);
            const uint ReturnCommand=0x100, RightButton=2, BottomAlign=0x20;
            return TrackPopupMenuEx(menu,ReturnCommand|RightButton|BottomAlign,point.x,point.y,hwnd,0);
        }
        finally
        {
            DestroyMenu(menu);
            PostMessage(hwnd,0,0,0);
        }
    }

    static readonly uint restore=RegisterWindowMessage("SimpleSyncRGB.Show.369114");
    static readonly uint stop=RegisterWindowMessage("SimpleSyncRGB.Quit.5DBD4299");
    static readonly uint restart=RegisterWindowMessage("TaskbarCreated");
    public static void Wake()=>PostMessage(0xffff,restore,0,0);
    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(nint window,uint flags);
    [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(nint window);
    readonly Microsoft.UI.Dispatching.DispatcherQueueTimer retry;
    bool registered;
    readonly Proc proc;
    IconData info;
    public Tray(nint hwnd,Action show,Action quit,Action displayChanged,Action<bool> powerChanged,Action<bool> sessionChanged,
        Func<TrayPower?> readPower,Action<TrayPower> setPower)
    {
        int size=(int)(GetDpiForWindow(hwnd)/6);
        info=new(){size=Marshal.SizeOf<IconData>(),handle=hwnd,id=1,flags=7,callback=0x8051,
            icon=LoadImage(0,Path.Combine(AppContext.BaseDirectory,"SimpleSyncRGB.ico"),1,size,size,0x10),tip="SimpleSyncRGB"};
        proc=(h,m,w,l,id,data)=>{
            if (m==stop && stop!=0) {quit();return 0;}
            if (m is 0x007e or 0x0219 or 0x001a) displayChanged(); // Display, device or settings change.
            // WM_POWERBROADCAST: suspend, automatic resume and interactive resume.
            if(m==0x0218 && w is 4 or 18 or 7 or 6) powerChanged(w==4);
            // WM_WTSSESSION_CHANGE, only for the session owning this window.
            if(m==0x02B1 && w is 7 or 8 && l==WindowsSession.Id)
                sessionChanged(w==7);
            if (m==restart) Shell_NotifyIcon(0,ref info);
            if (m==restore || (m==info.callback && (l==0x202 || l==0x400))) show();
            if (m==info.callback && l==0x205)
            {
                var power=readPower();
                switch(ShowMenu(h,power))
                {
                    case 1: show(); break;
                    case 2: quit(); break;
                    case 3 when power is {} action: setPower(action); break;
                }
                return 0;
            }
            return DefSubclassProc(h,m,w,l);
        };
        if (!SetWindowSubclass(hwnd,proc,1,0)) throw new InvalidOperationException("Tray initialization failed");
        // Remote Desktop Services can be starting during early sign-in.
        retry=Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
        retry.Interval=TimeSpan.FromSeconds(2);
        void Subscribe()
        {
            registered=registered || WTSRegisterSessionNotification(hwnd,0);
            var locked=WindowsSession.Locked();
            if(locked.HasValue) sessionChanged(locked.Value);
            if(registered && locked.HasValue) retry.Stop();
            else retry.Start();
        }
        retry.Tick+=(_,_)=>Subscribe();
        Subscribe();
        Shell_NotifyIcon(0,ref info);
    }
    public void Dispose()
    {
        retry.Stop();
        if(registered) WTSUnRegisterSessionNotification(info.handle);
        RemoveWindowSubclass(info.handle,proc,1);
        Shell_NotifyIcon(2,ref info);
        DestroyIcon(info.icon);
    }
}
