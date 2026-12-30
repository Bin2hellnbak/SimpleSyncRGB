using SimpleSyncRGB;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Text.Json;

void Check(bool ok) { if (!ok) throw new Exception("Check failed"); }
if(args is ["--aura-worker"]) {
    DeviceChecks.MockWorker();
    return;
}
if(args.Contains("--check-updates")){
    var live=await Update.Check(CancellationToken.None);
    Console.WriteLine($"Verified release metadata for {live?.Version} ({live?.Size} bytes)");
    return;
}
if(args.Contains("--check-aura-setup")){
    using var client=new HttpClient();
    var release=Update.AuraPackage;
    using var source=await client.GetStreamAsync($"https://github.com/Bin2hellnbak/SimpleSyncRGB/releases/download/v{release.Version}/SimpleSyncRGB-Aura-Setup.exe");
    using var dest=new FileStream(Path.GetTempFileName(),FileMode.Create,FileAccess.Write,FileShare.None,4096,FileOptions.DeleteOnClose);
    await release.Verify(source,dest,CancellationToken.None);
    Console.WriteLine($"Aura setup verified without launching. SDK present {Update.HasAuraSdk}, service present {Update.HasAuraService}");
    return;
}
if(args.Contains("--benchmark-screen")) {
    var proc=System.Diagnostics.Process.GetCurrentProcess();
    proc.Refresh();
    long memory=proc.PrivateMemorySize64;
    var timerBench=System.Diagnostics.Stopwatch.StartNew();
    int frames=0;
    using(var screen=new PrimaryScreen()) {
        var start=proc.TotalProcessorTime;
        timerBench.Restart();
        for(int i=0;i<100;i++) {
            if(screen.Read()!=null) frames++;
            await Task.Delay(85);
        }
        proc.Refresh();
        Console.WriteLine($"Frames {frames}, CPU {(proc.TotalProcessorTime-start).TotalSeconds/timerBench.Elapsed.TotalSeconds/Environment.ProcessorCount:P3}, private memory change {(proc.PrivateMemorySize64-memory)/1048576.0:F1} MiB");
        Check(frames>0);
    }
    return;
}
await UpdateTests.Run();
DeviceChecks.Recovery();
await DeviceChecks.RestoreBoard();
await DeviceChecks.ProfileReconnect();
await DeviceChecks.StalledScan();
var watch=new AuraProfileWatch();
watch.Start(100);
Check(!watch.Changed(100,1000) && !watch.Changed(0,1500));
Check(watch.Changed(200,2000));
watch.Start(200);
Check(!watch.Changed(201,3000) && !watch.Changed(202,30000));
Check(watch.Changed(202,32000) && !watch.Changed(202,64000));
watch.Start(0);
Check(!watch.Changed(0,65000) && !watch.Changed(300,66000));
Console.WriteLine("ASUS profile replacement, missing file and recovery cooldown passed");
if(args.Contains("--update-tests")) return;
Check(Lighting.Path.StartsWith(@"Software\DeskLinkTest_"));
try {
    using var root=Registry.CurrentUser.CreateSubKey(Lighting.Path);
    using var device=root.CreateSubKey(@"Devices\Mock");
    foreach(var k in new[]{root,device})
        foreach(var name in new[]{"AmbientLightingEnabled","Brightness","Color","UseSystemAccentColor","EffectType"})
            k.SetValue(name,1);
    Lighting.Apply("""{"state":"ON","brightness":72,"color":{"r":23,"g":197,"b":250}}""");
    Check(Lighting.Read()==new Light(true,72,23,197,250,false,0));
    Check((int)device.GetValue("Color")! == unchecked((int)0xfffac517));
    Console.WriteLine(Lighting.Read());
    foreach(var bad in new[]{"{}", "[]", """{"state":"OFF","brightness":101}""", """{"color":{"r":-1}}""", """{"state":"toggle"}"""}) {
        bool rejected=false;
        try { Lighting.Apply(bad); } catch {rejected=true;}
        Check(rejected && Lighting.Read().Enabled);
    }
    Lighting.Apply("""{"state":"OFF"}""");
    Check(Lighting.Read()==new Light(false,72,23,197,250,false,0));
    var folder=Directory.CreateTempSubdirectory("SimpleSyncRGB-power-");
    try {
        var lighting=new Engine(folder.FullName,Path.Combine(folder.FullName,"legacy"),false);
        Check(TrayPower.For(lighting.Current())==null);
        MenuChecks.Verify(lighting,null);
        await lighting.EnableDynamic(true);
        MenuChecks.Verify(lighting,"solid");
        Check(LightingMenu.Read(lighting).Choice(LightingMenu.FirstEffect+4)==null);
        var on=TrayPower.For(lighting.Current())!.Value;
        Check(on.Label=="Turn on" && await lighting.Manual(on.Body,false)==204);
        Check(Lighting.Read()==new Light(true,72,23,197,250,false,0));
        var off=TrayPower.For(lighting.Current())!.Value;
        Check(off.Label=="Turn off");
        // A remote off between right-click and selection must stay off.
        await lighting.Command("light","""{"state":"OFF"}""",false,default);
        Check(await lighting.Manual(off.Body,false)==204);
        Check(Lighting.Read()==new Light(false,72,23,197,250,false,0));
        Check(TrayPower.For(lighting.Current())==on);
        Check(!lighting.FollowAccent);
        foreach(string bad in new[]{"{}", """{"value":1}""","""{"value":true,"extra":false}"""})
            Check(await lighting.Command("follow_accent",bad,false,default)==400);
        Check(await lighting.Command("follow_accent","""{"value":true}""",false,default)==204);
        var accent=new Windows.UI.ViewManagement.UISettings().GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
        Check(Lighting.Read()==new Light(false,72,accent.R,accent.G,accent.B,false,0));
        await lighting.ApplyAccent(33,44,55);
        Check(Lighting.Read()==new Light(false,72,33,44,55,false,0));
        await lighting.Manual("""{"color":{"r":1,"g":2,"b":3}}""",false);
        await lighting.ApplyAccent(33,44,55);
        Check(Lighting.Read().R==1 && !lighting.FollowAccent);
        Check(await lighting.Manual("""{"state":"OFF","effect":"accent"}""",false)==204);
        Check(await lighting.Manual("""{"state":"ON","effect":"monitor"}""",false)==404);
        await lighting.Close();
        var again=new Engine(folder.FullName,Path.Combine(folder.FullName,"legacy"),false);
        await again.Start();
        Check(again.FollowAccent && Lighting.Read().R==accent.R);
        MenuChecks.Verify(again,"accent");
        Check(await again.Command("follow_accent","""{"value":false}""",false,default)==204);
        await again.ApplyAccent(100,90,80);
        Check(!again.FollowAccent && Lighting.Read()==new Light(false,72,accent.R,accent.G,accent.B,false,0));
        await again.Close();
        Console.WriteLine("Windows accent read, event deduplication, persisted opt-in and opt-out passed");
    } finally {folder.Delete(true);}
    Console.WriteLine("Tray power labels, remote changes and preserved Windows settings passed");
} finally { Registry.CurrentUser.DeleteSubKeyTree(Lighting.Path,false); }
// Exercise the real accent handler and the same milliseconds command used by DeskLink.
var accentFolder=Directory.CreateTempSubdirectory("SimpleSyncRGB-fade-");
var strip=new ReconnectingRgb();
var sync=new Engine(accentFolder.FullName,Path.Combine(accentFolder.FullName,"legacy"),false,strip);
try {
    await sync.SetVendor(sync.Razer,true);
    Check(await sync.SetFade(0)==204 && await sync.SetFollowAccent(true)==204);
    Check(await sync.Manual("""{"state":"ON","brightness":80,"color":{"r":255,"g":0,"b":0}}""",true)==204);
    Check(strip.Last==204 && !sync.FollowAccent);
    Check(await sync.SetFollowAccent(true)==204);
    Check(await sync.Razer.Command("""{"color":{"r":255,"g":0,"b":0}}""",()=>true)==204);
    Check(await sync.Command("fade","""{"milliseconds":1000}""",false,default)==204);
    await sync.ApplyAccent(0,0,255,true);
    Check(sync.Current() is {Level:80,B:255} && strip.Last!=0xcc0000);
    await Task.Delay(350);
    Check(strip.Last is int mid && (mid&255)>0 && (mid>>16)>0 && strip.Moving);
    await sync.ApplyAccent(0,255,0);
    await sync.SetFade(0);
    await Task.Delay(250);
    Check(strip.Last is int blend && (blend&255)>0 && (blend>>16)>0 && (blend>>8&255)>0);
    await Task.Delay(1000);
    Check(strip.Last==0xcc00 && !strip.Moving);
    int count=strip.Writes;
    await sync.ApplyAccent(0,255,0);
    Check(strip.Writes==count);
    await sync.ApplyAccent(255,0,0);
    Check(strip.Last==204);
    // A slow write can block the lamp gate before the first frame or during the fade.
    // In both cases the old wall clock could skip straight to the final colour.
    await sync.SetFade(250);
    foreach(bool before in new[]{true,false}) {
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        strip.DelayNext=release.Task;
        var busy=before ? sync.Razer.SelectDevice() : Task.CompletedTask;
        var frames=strip.Frames=new();
        var change=before ? sync.ApplyAccent(0,0,255) : sync.ApplyAccent(255,0,0);
        try {
            for(int i=0;i<100 && strip.DelayNext!=null;i++) await Task.Delay(10);
            Check(strip.DelayNext==null);
            await Task.Delay(350);
        } finally {release.SetResult();}
        await Task.WhenAll(change,busy);
        int end=before ? 0xcc0000 : 204;
        for(int i=0;i<100 && strip.Last!=end;i++) await Task.Delay(10);
        var colours=frames.ToArray();
        Console.WriteLine($"Driver stall {(before?"before":"during")} accent fade: {colours.Length} frames");
        Check(strip.Last==end && colours.Count(c=>c!=204 && c!=0xcc0000)>=4);
        int previous=before ? 204 : 0;
        foreach(int colour in colours) {
            int delta=(colour&255)-previous;
            Check(Math.Abs(delta)<=62 && (before ? delta<=0 : delta>=0));
            previous=colour&255;
        }
    }
    strip.Frames=null;
    await sync.SetFade(0);
    await sync.Manual("""{"state":"OFF"}""",true);
    await sync.ApplyAccent(4,5,6);
    Check(strip.Last==0 && sync.Current() is {Enabled:false,Level:80,R:4,G:5,B:6});
    Console.WriteLine("Accent fade, mid-transition retarget, duration snapshot, deduplication, instant and off passed");
} finally {
    await sync.Close();
    accentFolder.Delete(true);
}
var finder=new DominantColour();
var scene=new uint[336];
Check(finder.Pick(scene)==0);
scene[0]=0xffffff;
Check(finder.Pick(scene)==0);
// Dark room with a small warm light source. The mean alone would round to black.
Array.Fill(scene,0u);
Array.Fill(scene,0xff8800u,0,3);
Check(finder.Pick(scene)==0);
Array.Fill(scene,0x792900u,0,7);
Array.Fill(scene,0x502000u,7,6);
Array.Fill(scene,0xffec88u,13,2);
int glow=finder.Pick(scene);
Check((glow&255) is >=20 and <=36 && (glow>>8&255) is >=9 and <=25 && (glow>>16)<5);
Array.Clear(scene);
Check(finder.Pick(scene)==0);
Array.Fill(scene,0x1866bbu,0,10);
int coolGlow=finder.Pick(scene);
Check((coolGlow>>16) is >=15 and <=36 && (coolGlow&255)<5);
Array.Clear(scene);
Check(finder.Pick(scene)==0);
Console.WriteLine("Dim warm and cool highlights, isolated specks and exact black passed");
Array.Fill(scene,0x808080u);
Check(finder.Pick(scene)==0x8b8b8b);
Array.Fill(scene,0x9a4141u,0,140);
Array.Fill(scene,0x0000ffu,140,40);
int dominant=finder.Pick(scene);
Check((dominant&255)>120 && (dominant>>16)<40);
Array.Fill(scene,0x001000u);
Check(finder.Pick(scene)<0x101010);
var ambientFolder=Directory.CreateTempSubdirectory("SimpleSyncRGB-monitor-");
var lampMock=new ReconnectingRgb();
int reads=0,currentScreen=0xff0000;
Engine Ambient()=>new(ambientFolder.FullName,"",false,lampMock) {
    TestScreen=()=>{Interlocked.Increment(ref reads);return Volatile.Read(ref currentScreen);}
};
var ambient=Ambient();
try {
    await ambient.SetVendor(ambient.Razer,true);
    await ambient.SetFade(0);
    await ambient.Manual("""{"state":"ON","effect":"accent"}""",false);
    Check(ambient.FollowAccent && reads==0);
    Check(await ambient.Command("rgb","""{"state":"ON","effect":"monitor","brightness":80,"color":{"r":12,"g":23,"b":34}}""",false,default)==204);
    await Task.Delay(480);
    Check(!ambient.FollowAccent && reads>0 && lampMock.Last==0xcc0000 && ambient.FadeMs==0);
    Check(ambient.Current() is {Effect:"monitor",R:12,G:23,B:34});
    var saved=File.ReadAllText(Path.Combine(ambientFolder.FullName,"chroma.enabled"));
    int written=lampMock.Writes;
    await Task.Delay(350);
    Check(lampMock.Writes==written);
    Volatile.Write(ref currentScreen,glow);
    await Task.Delay(550);
    Check(lampMock.Last is int dim && (dim&255)>10 && (dim>>8&255)>5);
    Volatile.Write(ref currentScreen,0);
    await Task.Delay(550);
    Check(lampMock.Last==0 && ambient.Current() is {Enabled:true,Effect:"monitor"});
    Volatile.Write(ref currentScreen,0xff0000);
    await Task.Delay(550);
    Check(lampMock.Last==0xcc0000);
    await ambient.SetFade(5000);
    var trace=lampMock.Frames=new();
    Volatile.Write(ref currentScreen,255);
    await Task.Delay(550);
    Check(lampMock.Last==204 && trace.Any(c=>(c&255)>0 && (c>>16)>0));
    Check(saved==File.ReadAllText(Path.Combine(ambientFolder.FullName,"chroma.enabled")));
    await ambient.Close();
    ambient=Ambient();
    await ambient.Start();
    await ambient.Razer.Tick();
    await Task.Delay(500);
    Check(ambient.Current()?.Effect=="monitor" && lampMock.Last==204);
    await ambient.SetFade(0);
    await ambient.Manual("""{"state":"OFF"}""",false);
    await Task.Delay(150);
    int paused=reads;
    await Task.Delay(350);
    Check(lampMock.Last==0 && reads==paused);
    await ambient.Manual("""{"state":"ON"}""",false);
    await Task.Delay(500);
    Check(lampMock.Last==204);
    ambient.SessionChanged(true);
    await Task.Delay(220);
    paused=reads;
    await Task.Delay(300);
    Check(reads==paused && lampMock.Last==0);
    ambient.SessionChanged(false);
    await Task.Delay(500);
    Check(reads>paused && lampMock.Last==204);
    await ambient.Manual("""{"state":"ON","effect":"solid","color":{"r":0,"g":255,"b":0}}""",false);
    await Task.Delay(320);
    Check(lampMock.Last==0xcc00 && !ambient.FollowAccent);
    Console.WriteLine("Monitor dominance, low light, local-only samples, independent fade, idle writes, power and restart passed");
    var menu=LightingMenu.Read(ambient);
    MenuChecks.Verify(ambient,"solid");
    Check(menu.Choice(0)==null && menu.Choice(uint.MaxValue)==null);
    Check(await ambient.Command("rgb","""{"state":"OFF","brightness":42,"effect":"wave"}""",false,default)==204);
    MenuChecks.Verify(ambient,"wave");
    foreach(var code in new[]{"cycle","wave","accent","monitor","solid","profile"}) {
        var choice=menu.Choice(LightingMenu.FirstEffect+(uint)Array.FindIndex(LightingEffect.All,x=>x.Code==code));
        Check(choice!=null && await choice.Apply(ambient)==204);
        MenuChecks.Verify(ambient,code);
        if(code!="profile") Check(ambient.Current() is {Enabled:true,Level:42});
    }
    Check(ambient.Current()?.Controlled==false && !ambient.FollowAccent);
    Check(!ambient.ScreenUnavailable);
    Console.WriteLine("Native tray effect names, checkmarks, command routing, remote change, brightness and release passed");
} finally {await ambient.Close();ambientFolder.Delete(true);}
var migration=Directory.CreateTempSubdirectory("SimpleSyncRGB-test-").FullName;
var legacyFolder=Path.Combine(migration,"old");
var fresh=Path.Combine(migration,"new");
var first=new Engine(Path.Combine(migration,"clean"),legacyFolder,false);
Check(first.Current()==null && !first.DynamicEnabled);
await first.SetVendor(first.Corsair,true);
Check(first.Current() is {Controlled:false} && !first.Razer.Enabled && !first.Aura.Enabled);
Check(new Engine(Path.Combine(migration,"clean"),legacyFolder,false).Corsair.Enabled);
await first.SetVendor(first.Corsair,false);
Check(first.Current()==null);
Console.WriteLine("Fresh opt-in, persisted selection and disabled lighting passed");
Directory.CreateDirectory(legacyFolder);
File.WriteAllText(Path.Combine(legacyFolder,"icue.enabled"),"1");
File.WriteAllText(Path.Combine(legacyFolder,"identity.bin"),"test");
File.WriteAllText(Path.Combine(legacyFolder,"dynamic.disabled"),"1");
Engine.Import(fresh,legacyFolder);
Check(File.Exists(Path.Combine(fresh,"icue.enabled")) && File.Exists(Path.Combine(fresh,"dynamic.disabled")));
Check(!File.Exists(Path.Combine(fresh,"identity.bin")));
File.Delete(Path.Combine(fresh,"icue.enabled"));
Engine.Import(fresh,legacyFolder);
Check(!File.Exists(Path.Combine(fresh,"icue.enabled")));
var engine=new Engine(fresh,legacyFolder,false);
Check(engine.FadeMs==750);
foreach(var bad in new[]{"{}", """{"milliseconds":-50}""","""{"milliseconds":5050}""","""{"milliseconds":51}""","""{"milliseconds":0,"extra":0}"""})
    Check(await engine.Command("fade",bad,false,default)==400);
Check(await engine.Command("fade","""{"milliseconds":5000}""",false,default)==204);
Check(new Engine(fresh,legacyFolder,false).FadeMs==5000);
Check(await engine.SetFade(0)==204);
Check(new Engine(fresh,legacyFolder,false).FadeMs==0);
File.WriteAllText(Path.Combine(fresh,"fade-ms.txt"),"broken");
Check(new Engine(fresh,legacyFolder,false).FadeMs==750);
Console.WriteLine("Fade validation, instant, restart and corrupt setting recovery passed");
Directory.Delete(migration,true);
Console.WriteLine("One-time RGB-only migration passed");
var taskXml=System.Xml.Linq.XDocument.Parse(SignIn.Preview());
string? Field(string key)=>taskXml.Descendants().FirstOrDefault(x=>x.Name.LocalName==key)?.Value;
Check(Field("Command")==Environment.ProcessPath && Field("Arguments")=="--startup");
Check(Field("LogonTrigger")!=null && Field("Delay")==null);
Check(Field("RunLevel")!="HighestAvailable" && Field("Priority")=="5");
Check(Field("ExecutionTimeLimit")=="PT0S");
Console.WriteLine("Silent logon task XML and least privilege checks passed");

Check(AuraDriver.Hsl(0)==(0,0,0) && AuraDriver.Hsl(0xFFFFFF)==(0,0,1));
Check(AuraDriver.Hsl(0xFFFF00)==(0.5,1,0.5));
string[] kinds=["Mainboard_Master","VGA card","DRAM","AddressableStrip"];
var inventory="<root><devicelist>"+string.Concat(kinds.Select(k=>$"<device><type>{k}</type><model>test</model></device>"))+"</devicelist></root>";
var fixture="<root><header>AURA_3.0</header><app>AuraSync</app><viewport>"+
    string.Concat(kinds.Select((k,i)=>$"<group key='StaticSingleEff{i}'><device><type>{k}</type><model>test</model></device></group>"))+
    "</viewport><effectList>"+string.Concat(kinds.Select((_,i)=>$"<effect key='StaticSingleEff{i}'><initColor><hue>0</hue><saturation>0</saturation><lightness>0</lightness></initColor></effect>"))+
    "</effectList></root>";
var painted=AuraDriver.Paint(fixture,inventory,0xff00f2);
var onlyGpu=inventory.Replace("Mainboard_Master","Disconnected");
Check(AuraDriver.LiveMask(onlyGpu)==2 && AuraDriver.LiveMask(inventory)==3);
Check(AuraDriver.Paint(fixture,onlyGpu,0x7c0202).Applied==2);
Check(painted.Applied==3);
Check(System.Xml.Linq.XElement.Parse(painted.Script).Descendants("hue").Select(h=>h.Value).SequenceEqual(["0.824837","0.824837","0","0"]));
Check(AuraDriver.Paint(fixture,inventory.Replace("VGA card","Disconnected"),0).Applied==1);
Console.WriteLine("ASUS static colour, board, GPU and excluded DRAM/strip checks passed");
using(var direct=new MemoryStream(new byte[]{0,0,0,3})) {
    await AuraDriver.SendDirect(direct,0xAABBCC,CancellationToken.None);
    Check(direct.ToArray().SequenceEqual(new byte[]{0xCC,0xBB,0xAA,3}));
}
foreach(byte partial in new byte[]{0,1,2}) {
    using var direct=new MemoryStream(new byte[]{0,0,0,partial});
    try {await AuraDriver.SendDirect(direct,0,CancellationToken.None);throw new Exception("Partial Aura reply accepted");}
    catch(IOException) {}
}
Console.WriteLine("Direct RGB byte order and both-device acknowledgement passed");
var colorQueue=AuraDriver.Queue<int>();
var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var ack=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var delivered=new List<int>();
var drain=AuraDriver.Drain(colorQueue.Reader,async color=>{
    delivered.Add(color);
    entered.TrySetResult();
    await ack.Task;
});
colorQueue.Writer.TryWrite(1);
await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
for(int i=2;i<=100;i++) colorQueue.Writer.TryWrite(i);
colorQueue.Writer.Complete();
ack.SetResult();
await drain.WaitAsync(TimeSpan.FromSeconds(1));
Check(delivered.SequenceEqual([1,100]));
Console.WriteLine("Aura burst coalescing and immediate reply handling passed");

var mock=new FakeRgb();
var rgb=new VendorLight(Path.Combine(Path.GetTempPath(),"DeskLinkRGB"+Guid.NewGuid().ToString("N")),mock,()=>{},fadeMs:0);
try {
    await rgb.Enable(true);
    const string solid="""{"state":"ON","brightness":50,"color":{"r":255,"g":0,"b":100}}""";
    Check(await rgb.Command(solid,()=>false)==403 && mock.Last==null);
    Check(await rgb.Command(solid,()=>true)==204 && mock.Last==0x320080);
    mock.Last=0;
    await rgb.Tick();
    Check(mock.Last==0); // Single-write drivers must stay idle.
    mock.RefreshSolid=true;
    await rgb.Tick();
    Check(mock.Last==0x320080);
    await rgb.Suspend(locked:true);
    await rgb.Tick();
    mock.Last=123;
    await rgb.Tick();
    Check(mock.Last==0);
    await rgb.Wake();
    Check(mock.Last==0x320080);
    Check(await rgb.Command("""{"state":"OFF"}""",()=>true)==204 && mock.Last==0);
    mock.Last=123;
    await rgb.Tick();
    Check(mock.Last==0);
    mock.RefreshSolid=false;
    Check(await rgb.Command("""{"state":"ON"}""",()=>true)==204 && mock.Last==0x320080);
    Check(await rgb.Command("""{"release":true}""",()=>true)==204 && mock.Last==null);
    mock.Fail=true;
    Check(await rgb.Command(solid,()=>true)==409 && rgb.State!.Controlled);
    mock.Fail=false;
    await rgb.Tick();
    Check(mock.Last==0x320080);
    await rgb.Close();
    await rgb.Resume();
    await rgb.Tick();
    Check(mock.Last==0x320080);
    mock.Fail=true;
    await rgb.Tick();
    Check(mock.Last==null && rgb.State!.Controlled);
    mock.Fail=false;
    await rgb.Tick();
    Check(mock.Last==0x320080);
} finally {await rgb.Enable(false);}
Check(Chroma.Validate("http://localhost:60655/chromasdk").Length>0);
foreach(var url in new[]{"http://localhost:1234/other","http://localhost:80/chromasdk","http://example.org:6555/chromasdk","http://localhost:1234/chromasdk?x"})
{
    try {Chroma.Validate(url);throw new Exception("Unexpected Chroma address accepted");}
    catch(IOException){}
}
Console.WriteLine("RGB opt-in, brightness, off, release, validation and failure checks passed");

var sdk=new ReconnectingRgb();
var lamp=new VendorLight(Path.Combine(Path.GetTempPath(),"DeskLinkRecovery"+Guid.NewGuid().ToString("N")),sdk,()=>{},fadeMs:0);
try {
    await lamp.Enable(true);
    Check(await lamp.Command("""{"state":"ON","brightness":50,"color":{"r":255,"g":0,"b":100}}""",()=>true)==204);
    sdk.Online=false;
    sdk.Last=null;
    await lamp.Tick();
    Check(lamp.State!.Enabled && lamp.State.Controlled && sdk.Listening && sdk.Writes==1);
    sdk.Online=true;
    await lamp.Tick();
    Check(sdk.Last==0x320080 && sdk.Writes==2);
    await lamp.Tick();
    Check(sdk.Writes==2);
    sdk.Revision++; // A fast restart between ticks, or a later device arrival.
    await lamp.Tick();
    Check(sdk.Writes==3 && sdk.Last==0x320080);
    sdk.Online=false;
    Check(await lamp.Command("""{"state":"OFF"}""",()=>true)==409);
    sdk.Online=true;
    await lamp.Tick();
    Check(sdk.Last==0 && !lamp.State.Enabled);
    sdk.Online=false;
    Check(await lamp.Command("""{"state":"ON","brightness":100}""",()=>true)==409);
    sdk.Online=true;
    await lamp.Tick();
    Check(sdk.Last==0x6400FF);
    Check(await lamp.Command("""{"release":true}""",()=>true)==204);
    sdk.Revision++;
    await lamp.Tick();
    Check(sdk.Last==null && !sdk.Listening);
    Check(await lamp.Command("""{"state":"ON"}""",()=>true)==204);
    await lamp.Enable(false);
    sdk.Revision++;
    await lamp.Tick();
    Check(sdk.Last==null && !sdk.Listening);
} finally {await lamp.Enable(false);}
Console.WriteLine("iCUE recovery, quick restart, device arrival, pending commands and release passed");

var bootFlag=Path.Combine(Path.GetTempPath(),"DeskLinkBoot"+Guid.NewGuid().ToString("N"));
var cold=new ReconnectingRgb();
VendorLight Restart()=>new(bootFlag,cold,()=>{},fadeMs:0);
var boot=Restart();
try {
    await boot.Enable(true);
    await boot.Resume();
    await boot.Tick();
    Check(!cold.Listening); // Legacy enabled flag, no override.
    Check(await boot.Command("""{"state":"ON","brightness":50,"color":{"r":255,"g":0,"b":100}}""",()=>true)==204);
    await boot.Close();
    cold.Online=false;
    var rgbReady=new TaskCompletionSource();
    boot=new(bootFlag,cold,()=>{},rgbReady.Task,fadeMs:0);
    await boot.Resume();
    await boot.Tick();
    Check(!cold.Listening && boot.State!.Controlled);
    rgbReady.SetResult();
    await boot.Tick();
    Check(cold.Listening && cold.Last==null && boot.State!.Controlled);
    await boot.Tick();
    cold.Online=true;
    cold.Revision++;
    await boot.Tick();
    Check(cold.Last==0x320080);
    await boot.Close();
    boot=new(bootFlag,cold,()=>{},new TaskCompletionSource().Task,fadeMs:0);
    await boot.Resume();
    await boot.Tick();
    Check(!cold.Listening);
    await boot.Command("""{"state":"ON","color":{"r":0,"g":255,"b":0}}""",()=>true);
    await boot.Tick();
    Check(cold.Last==0x008000);
    await boot.Command("""{"state":"OFF"}""",()=>true);
    await boot.Close();
    boot=Restart();
    await boot.Resume();
    await boot.Tick();
    Check(cold.Last==0 && !boot.State!.Enabled && boot.State.Level==50);
    await boot.Command("""{"state":"ON"}""",()=>true);
    Check(cold.Last==0x008000);
    await boot.Command("""{"release":true}""",()=>true);
    await boot.Close();
    boot=Restart();
    await boot.Resume();
    await boot.Tick();
    Check(!cold.Listening && !boot.State!.Controlled);
    File.WriteAllText(bootFlag,"broken JSON");
    await boot.Resume();
    await boot.Tick();
    Check(!cold.Listening);
    await boot.Command("""{"state":"ON"}""",()=>true);
    await boot.Enable(false);
    boot=Restart();
    await boot.Resume();
    await boot.Tick();
    Check(!cold.Listening && !boot.Enabled);
} finally {await boot.Enable(false);}
Console.WriteLine("Cold boot before iCUE, off, release, corrupt state and disabled recovery passed");

Check(Rainbow.Color(0,100)==255 && Rainbow.Color(512,100)==0xff00 && Rainbow.Color(1024,100)==0xff0000);
Check(Rainbow.Color(-1,50)==Rainbow.Color(1535,50) && Rainbow.Color(0,50)==128);
Check(Icue.StripOffsets([60,40,20,160,180,200]).SequenceEqual([1024,512,0,0,512,1024]));
for(int row=0;row<4;row++) {
    var report=O11Wave.Report(row,0,50);
    Check(report.Length==91 && report[8]==3 && report[11]==row && report[13]==15);
    if(row==0) Check(report[29]==128 && report[30]==0 && report[31]==0);
    Check(report.Skip(3).Take(87).Aggregate(0,(a,b)=>a^b)==0);
    Check(Enumerable.Range(0,16).Select(i=>BitConverter.ToString(report,14+i*3,3)).Distinct().Count()==11);
}
var paths=Enumerable.Range(0,4).SelectMany(r=>Enumerable.Range(0,16).Select(c=>O11Wave.Distance(r,c))).ToArray();
for(int pixel=0;pixel<44;pixel++) Check(paths.Count(v=>v==pixel)==(pixel<24 ? 1 : 2));
Check(O11Wave.Distance(0,5)==0 && O11Wave.Distance(3,0)==23);
Check(O11Wave.Distance(3,6)==24 && O11Wave.Distance(3,11)==24);
Check(O11Wave.Distance(0,10)==43 && O11Wave.Distance(0,15)==43);
Check(O11Wave.Report(4,0,100)[11]==8);
Check(!new O11Wave.Request(0x102030,0,true).Static);
Check(new O11Wave.Request(0x102030,0,false).Static);
Check(!new O11Wave.Request(0,100,false).Static);
var caseAck=O11Wave.Report(3,0,0,0xFF0000);
Check(!O11Wave.Displaced(caseAck,0xFF3B00));
caseAck[1]=2;
Check(O11Wave.Displaced(caseAck,0xFF3B00));
Check(!O11Wave.Displaced(caseAck,0xFF0000));
caseAck[60]=42;
Check(O11Wave.Displaced(caseAck,0xFF0000));
caseAck[13]=255;
Check(!O11Wave.Displaced(caseAck,0xFF0000));
foreach(int solid in new[]{0,0xFF3300,0x0080FF}) {
    var packet=O11Wave.Solid(solid);
    Check(packet.Length==91 && packet[6]==9 && packet[7]==15 && packet[8]==2);
    Check(packet[9]==0 && packet[10]==0 && packet[11]==1 && packet[14]==1);
    Check(packet[15]==(byte)solid && packet[16]==(byte)(solid>>8) && packet[17]==(byte)(solid>>16));
    Check(packet.Skip(3).Take(87).Aggregate(0,(a,b)=>a^b)==0);
    packet[1]=2;
    Check(!O11Wave.Displaced(packet,solid) && O11Wave.Displaced(packet,solid^1));
    for(int row=0;row<4;row++) {
        var frame=O11Wave.Report(row,777,0,solid);
        for(int col=0;col<16;col++) {
            int index=14+col*3;
            Check((frame[index] | frame[index+1]<<8 | frame[index+2]<<16)==solid);
        }
    }
}
await DeviceChecks.Run();
var keys=(int[][])Chroma.Grid("keyboard",0,100);
Check(keys.Length==6 && keys[0].Length==22 && keys[0].Distinct().Count()==22 && keys[0].SequenceEqual(keys[5]));
using(var frame=new MemoryStream(new byte[]{0,0,0,0,3})) {
    await AuraDriver.SendDirect(frame,AuraDriver.Pack(1024,80),CancellationToken.None,true);
    Check(frame.ToArray().SequenceEqual(new byte[]{0,4,80,1,3}));
}
var animDriver=new ReconnectingRgb();
int notifications=0;
var anim=new VendorLight(bootFlag+"-animation",animDriver,()=>notifications++,fadeMs:0);
try {
    await anim.Enable(true);
    await anim.Command("""{"state":"ON","effect":"cycle"}""",()=>true);
    int before=notifications;
    await Task.Delay(300);
    Check(animDriver.Writes>=3 && before==notifications);
    await anim.Command("""{"state":"OFF"}""",()=>true);
    await Task.Delay(120);
    Check(animDriver.Last==0);
    await anim.Command("""{"state":"ON","effect":"wave","brightness":35}""",()=>true);
    await anim.Close();
    await anim.Resume();
    await anim.Tick();
    Check(anim.State!.Effect=="wave" && anim.State.Level==35);
    var wave=anim.State;
    await anim.Command(TrayPower.For(anim.State)!.Value.Body,()=>true);
    Check(anim.State==(wave with { Enabled=false }) && animDriver.Last==0);
    await anim.Command(TrayPower.For(anim.State)!.Value.Body,()=>true);
    Check(anim.State==wave);
    await anim.Command("""{"state":"ON","color":{"r":255,"g":0,"b":0}}""",()=>true);
    await Task.Delay(120);
    Check(anim.State!.Effect=="solid" && animDriver.Last==89);
} finally {await anim.Enable(false);}
Console.WriteLine("Rainbow tick, brightness, grid, wave transport, persistence and solid restore passed");

Check(AuraDriver.BlendPacket(0x332211,1024,75).SequenceEqual(new byte[]{17,34,51,0,4,75}));
var half=new LightFrame(0xff,0).Blend(new(0,100),0.5);
Check(half==new LightFrame(128,50) && Rainbow.Overlay(half.Color,512,half.Wave)==0x8080);
Check(Rainbow.Overlay(half.Color,0,half.Wave)==255);
Check(new LightFrame(255,0).Blend(new(0xff0000,0),.5)==new LightFrame(0x800080,0));
var fadeDriver=new ReconnectingRgb();
var fadeLamp=new VendorLight(bootFlag+"-fade",fadeDriver,()=>{},fadeMs:400);
try {
    await fadeLamp.Enable(true);
    await fadeLamp.Command("""{"state":"ON","color":{"r":255,"g":0,"b":0}}""",()=>true);
    Check(fadeDriver.Last==0 && fadeLamp.State!.Color==255);
    await Task.Delay(180);
    Check(fadeDriver.Last is >0 and <255 && fadeDriver.Moving);
    int prior=fadeDriver.Last!.Value;
    await fadeLamp.Command("""{"state":"ON","color":{"r":0,"g":0,"b":255}}""",()=>true);
    Check(fadeDriver.Last>=prior && fadeDriver.Last<256);
    await Task.Delay(550);
    Check(fadeDriver.Last==0xff0000);
    int stable=fadeDriver.Writes;
    await Task.Delay(100);
    Check(fadeDriver.Writes==stable);
    await fadeLamp.Command("""{"state":"OFF"}""",()=>true);
    await Task.Delay(170);
    Check(fadeDriver.Last is >0 and <0xff0000);
    await Task.Delay(400);
    Check(fadeDriver.Last==0);
    await fadeLamp.Command("""{"state":"ON"}""",()=>true);
    await fadeLamp.Close();
    await fadeLamp.Resume();
    await fadeLamp.Tick();
    Check(fadeDriver.Last==0);
    await Task.Delay(550);
    Check(fadeDriver.Last==0xff0000);
    fadeDriver.Revision++;
    await fadeLamp.Tick();
    Check(fadeDriver.Last==0);
    await Task.Delay(550);
    Check(fadeDriver.Last==0xff0000);
    var saved=fadeLamp.State;
    await fadeLamp.Suspend();
    Check(fadeDriver.Last==0 && fadeLamp.State==saved);
    int writes=fadeDriver.Writes;
    await fadeLamp.Tick();
    Check(fadeDriver.Writes==writes);
    await fadeLamp.Command("""{"color":{"r":255,"g":0,"b":0}}""",()=>true);
    Check(fadeDriver.Last==0);
    await fadeLamp.PrepareWake();
    await fadeLamp.Wake();
    await Task.Delay(175);
    Check(fadeDriver.Last is >0 and <255);
    await fadeLamp.Wake();
    await Task.Delay(400);
    Check(fadeDriver.Last==255 && !fadeDriver.Moving);
    await fadeLamp.Command("""{"state":"OFF"}""",()=>true);
    await fadeLamp.Suspend();
    await fadeLamp.PrepareWake();
    await fadeLamp.Wake();
    Check(fadeDriver.Last==0 && fadeLamp.State?.Enabled==false);
    Console.WriteLine("Suspend, wake, queued changes, duplicate resume and off state passed");
    Console.WriteLine($"Windows session lock flag: {WindowsSession.Locked()}");
    bool lockAtWake=false;
    var sessionLights=new SessionLighting(()=>lockAtWake,fadeLamp);
    await sessionLights.Change(session:true);
    await sessionLights.Change(session:false);
    Check(fadeDriver.Last==0);
    await fadeLamp.Command("""{"state":"ON"}""",()=>true);
    await Task.Delay(540);
    Check(fadeDriver.Last==255);
    var darkening=sessionLights.Change(request:true);
    await Task.Delay(180);
    Check(fadeDriver.Last is >0 and <255);
    await darkening;
    Check(fadeDriver.Last==0);
    await sessionLights.Change(session:true);
    await sessionLights.Change(request:false);
    await sessionLights.Change(session:true);
    await fadeLamp.Command("""{"color":{"r":0,"g":255,"b":0}}""",()=>true);
    fadeDriver.Revision++;
    await fadeLamp.Tick();
    Check(fadeDriver.Last==0 && fadeLamp.State?.Color==0xff00);
    await sessionLights.Change(sleep:true);
    await sessionLights.Change(sleep:false);
    await sessionLights.Change(sleep:false);
    await Task.Delay(500);
    Check(fadeDriver.Last==0);
    await sessionLights.Change(session:false);
    await Task.Delay(170);
    Check(fadeDriver.Last is >0 and <0xff00);
    await Task.Delay(400);
    Check(fadeDriver.Last==0xff00);
    await sessionLights.Change(sleep:true);
    lockAtWake=true;
    await sessionLights.Change(sleep:false);
    await Task.Delay(520);
    Check(fadeDriver.Last==0);
    await sessionLights.Change(session:false);
    await Task.Delay(550);
    Check(fadeDriver.Last==0xff00);
    await sessionLights.Change(sleep:true);
    lockAtWake=false;
    var waking=sessionLights.Change(sleep:false);
    await Task.Delay(120);
    await sessionLights.Change(session:true);
    await waking;
    await Task.Delay(510);
    Check(fadeDriver.Last==0);
    await fadeLamp.Command("""{"state":"OFF"}""",()=>true);
    await sessionLights.Change(session:false);
    Check(fadeDriver.Last==0);
    Console.WriteLine("Lock fade, locked reconnect, deferred colour, locked wake, late lock and unlock passed");
} finally {await fadeLamp.Enable(false);}
Console.WriteLine("Startup, reconnect, interruption, power, mixed wave and idle fade checks passed");

sealed class ReconnectingRgb : IReconnectableRgb
{
    public bool Listening {get;private set;}
    public bool Online {get;set;}=true;
    public int Revision {get;set;}
    public int Writes;
    public bool Moving;
    public async Task Transition(int color){await Set(color);Moving=true;}
    public int? Last;
    public volatile Task? DelayNext;
    public System.Collections.Concurrent.ConcurrentQueue<int>? Frames;
    public async Task Set(int color){
        var delay=Interlocked.Exchange(ref DelayNext,null);
        var frames=Frames;
        if(delay!=null) await delay;
        Moving=false;
        Listening=true;
        if(!Online) throw new IOException();
        frames?.Enqueue(color);
        Last=color;
        Writes++;
    }
    public Task Release(){Last=null;Listening=false;return Task.CompletedTask;}
}

sealed class FakeRgb : IRgbDriver
{
    public int? Last;
    public bool RefreshSolid {get;set;}
    public bool Fail;
    public Task Check()=>Fail ? Task.FromException(new IOException()) : Task.CompletedTask;
    public Task Set(int color){if(Fail) throw new IOException(); Last=color;return Task.CompletedTask;}
    public Task Release(){Last=null;return Task.CompletedTask;}
}

static class MenuChecks
{
    [DllImport("user32")] static extern int GetMenuItemCount(nint menu);
    [DllImport("user32")] static extern nint GetSubMenu(nint menu,int position);
    [DllImport("user32")] static extern uint GetMenuItemID(nint menu,int position);
    [DllImport("user32")] static extern uint GetMenuState(nint menu,uint item,uint flags);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetMenuString(nint menu,uint item,System.Text.StringBuilder text,int size,uint flags);
    static string Label(nint menu,uint index)
    {
        var text=new System.Text.StringBuilder(80);
        GetMenuString(menu,index,text,text.Capacity,0x400);
        return text.ToString();
    }

    public static void Verify(Engine engine,string? selected)
    {
        var options=LightingMenu.Read(engine);
        nint menu=options.Create();
        try {
            int count=selected==null?2:4;
            if(menu==0 || GetMenuItemCount(menu)!=count || Label(menu,0)!="Open app" || Label(menu,(uint)count-1)!="Exit")
                throw new Exception("Tray root");
            if(selected==null) return;
            nint child=GetSubMenu(menu,2);
            string[] expected=engine.HasVendor
                ? ["Solid","Rainbow cycle","Rainbow wave","Follow Windows accent colour","Follow monitor colour","Vendor profile"]
                : ["Solid","Follow Windows accent colour"];
            if(Label(menu,1)!=options.Power?.Label || Label(menu,2)!="Effect" || GetMenuItemCount(child)!=expected.Length)
                throw new Exception("Effect submenu");
            int checkedItems=0;
            for(int i=0;i<expected.Length;i++) {
                uint id=GetMenuItemID(child,i);
                var choice=options.Choice(id);
                bool marked=(GetMenuState(child,id,0)&8)!=0;
                if(marked) checkedItems++;
                if(Label(child,(uint)i)!=expected[i] || choice?.Label!=expected[i] || marked!=(choice.Code==selected))
                    throw new Exception("Tray effect mismatch");
            }
            if(checkedItems!=1) throw new Exception("Expected one selected effect");
        } finally {if(menu!=0) LightingMenu.DestroyMenu(menu);}
    }
}
