using System.Runtime.InteropServices;
using System.Text.Json;

namespace SimpleSyncRGB;

// Both the editor and native tray menu use these names and the same selection.
sealed record LightingEffect(string Code,string Label,bool NeedsVendor=false)
{
    internal static readonly LightingEffect[] All=[
        new("solid","Solid"),
        new("cycle","Rainbow cycle",true),
        new("wave","Rainbow wave",true),
        new("accent","Follow Windows accent colour"),
        new("monitor","Follow monitor colour",true),
        new("profile","Vendor profile",true)
    ];

    internal static int Selected(RgbState? state,bool followAccent)
    {
        string code=followAccent?"accent":state is {Controlled:false}?"profile":state?.Effect??"solid";
        return Math.Max(0,Array.FindIndex(All,item=>item.Code==code));
    }

    internal string Body(bool on,int brightness,int r,int g,int b)=>
        Code=="profile" ? """{"release":true}""" : JsonSerializer.Serialize(new {
            state=on?"ON":"OFF",brightness,effect=Code,color=new {r,g,b}});

    // Read the latest colour and level at selection time, even if the user
    // changed them from Home Assistant while the menu was open.
    internal Task<int> Apply(Engine engine)
    {
        if((NeedsVendor && !engine.HasVendor) || engine.Current() is not {} state)
            return Task.FromResult(404);
        return engine.Manual(Body(true,state.Level==0?100:state.Level,state.R,state.G,state.B),false);
    }
}

readonly record struct LightingMenu(TrayPower? Power,int Selected,bool HasVendor)
{
    internal static LightingMenu Read(Engine engine)
    {
        var current=engine.Current();
        return new(TrayPower.For(current),LightingEffect.Selected(current,engine.FollowAccent),engine.HasVendor);
    }

    internal const uint Open=1,Exit=2,Toggle=3,FirstEffect=10;
    const uint Checked=8,Popup=0x10;
    [DllImport("user32")] static extern nint CreatePopupMenu();
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern bool AppendMenu(nint menu,uint flags,nuint command,string text);
    [DllImport("user32")] internal static extern bool DestroyMenu(nint menu);

    internal LightingEffect? Choice(uint id)
    {
        if(Power==null || id<FirstEffect || id-FirstEffect>=LightingEffect.All.Length) return null;
        var item=LightingEffect.All[id-FirstEffect];
        return HasVendor || !item.NeedsVendor ? item : null;
    }

    internal nint Create()
    {
        var menu=CreatePopupMenu();
        if(menu==0) return 0;
        AppendMenu(menu,0,Open,"Open app");
        if(Power is {} action) {
            AppendMenu(menu,0,Toggle,action.Label);
            var effects=CreatePopupMenu();
            if(effects!=0) {
                for(uint i=0;i<LightingEffect.All.Length;i++) {
                    if(Choice(FirstEffect+i) is {} item)
                        AppendMenu(effects,i==Selected?Checked:0,FirstEffect+i,item.Label);
                }
                // Windows owns the child menu once it is attached.
                if(!AppendMenu(menu,Popup,(nuint)effects,"Effect")) DestroyMenu(effects);
            }
        }
        AppendMenu(menu,0,Exit,"Exit");
        return menu;
    }
}
