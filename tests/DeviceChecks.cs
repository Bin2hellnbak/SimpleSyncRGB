using SimpleSyncRGB;
using System.Text;
using System.IO.Pipes;

static class DeviceChecks
{
    static void Assert(bool pass) {if(!pass) throw new Exception("RGB inventory regression");}
    internal static async Task StalledScan()
    {
        var guard=new AuraScanGuard();
        guard.TimedOut();
        Assert(!guard.Paused);
        guard.TimedOut();
        Assert(guard.Paused && !guard.Returned(2));
        for(int i=0;i<126;i++) Assert(!guard.Returned(2) && guard.Paused);
        Assert(guard.Returned(3) && !guard.Paused);

        var driver=new AuraDriver {TestPipe="SimpleSyncRGB.Test."+Guid.NewGuid()+".",ScanTimeout=250};
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(16));
        var token=stop.Token;
        async Task Attempt(bool expectScan,bool paused)
        {
            using var server=new NamedPipeServerStream(driver.TestPipe+"4",PipeDirection.InOut,1,
                PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            var connection=server.WaitForConnectionAsync(token);
            try {
                await driver.Set(0x7C0202);
                if(expectScan) {
                    await connection;
                    var greeting=new byte[4];
                    await server.ReadExactlyAsync(greeting,token);
                }
                while(!driver.Static) await Task.Delay(5,token);
                Assert(connection.IsCompleted==expectScan && driver.Status.Contains("Direct scan paused")==paused);
            } finally {await driver.Release();}
        }
        await Attempt(true,false);
        await Attempt(true,true);
        await Attempt(false,true);
        driver.RefreshDevices();
        await Attempt(true,false);
        Console.WriteLine("Hung Aura scans stop after two timeouts across sessions and resume on device return or manual refresh");
    }
    internal static async Task ProfileReconnect()
    {
        var driver=new AuraDriver {TestPipe="SimpleSyncRGB.Test."+Guid.NewGuid()+".",TestStamp=100,TestNow=5000};
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token=stop.Token;
        const int blue=0xB4764A;
        async Task Connect(Func<Task> send,long duringHandshake)
        {
            using var server=new NamedPipeServerStream(driver.TestPipe+"4",PipeDirection.InOut,1,
                PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
            await send();
            await server.WaitForConnectionAsync(token);
            var greeting=new byte[4];
            await server.ReadExactlyAsync(greeting,token);
            Assert(BitConverter.ToUInt32(greeting)==0x34424C44u);
            // The old SDK session releases asynchronously while the new one
            // is enumerating. ASUS saves its old black effect at this point.
            driver.TestStamp=duringHandshake;
            await server.WriteAsync(new byte[]{2,0,0,1,0,5,0,0,0,0,2,0,22,0,0},token);
            var frame=new byte[14];
            await server.ReadExactlyAsync(frame,token);
            Assert(frame.SequenceEqual(AuraDriver.SelectedPacket(blue,0,0,3)));
            await server.WriteAsync(BitConverter.GetBytes(3UL),token);
            while(!driver.Streaming) await Task.Delay(5,token);
        }
        try {
            await Connect(()=>driver.Set(blue),101);
            await driver.Check();
            Assert(driver.Streaming);
            driver.TestStamp=200;
            await Connect(driver.Check,201);
            foreach(long t in new long[]{10000,35000,40000,70000,125000}) {
                driver.TestNow=t;
                await driver.Check();
                Assert(driver.Streaming);
            }
            driver.TestStamp=300;
            await Connect(driver.Check,301);
            Assert(driver.Streaming);
        } finally {await driver.Release();}
        Console.WriteLine("Aura reconnect ignores its own delayed profile write, preserves colour and detects a later takeover");
    }
    // Same stdin/stdout protocol as the isolated worker. Fail if recovery
    // writes black, repeats the first colour or restores an old frame.
    public static void MockWorker()
    {
        foreach(var (request,reply) in new[]{("7C0202","2"),("0000FF","2"),("check","3"),("0000FF","3")}) {
            if(Console.ReadLine()!=request) {Console.Error.WriteLine("error");return;}
            Console.Error.WriteLine(reply);
        }
        if(Console.ReadLine()!=null) Console.Error.WriteLine("error");
    }
    internal static async Task RestoreBoard()
    {
        string path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".targets");
        File.WriteAllText(path,"3");
        var driver=new AuraDriver(history:path);
        async Task Until(Func<bool> test) {
            for(int i=0;i<500 && !test();i++) await Task.Delay(10);
            Assert(test());
        }
        try {
            await driver.Set(0x7C0202);
            await Until(()=>driver.Status.Contains("Motherboard missing"));
            await driver.Set(0x0000FF);
            await Until(()=>!driver.FramePending);
            await driver.Check();
            await Until(()=>driver.Status=="Static · Motherboard + GPU");
            Assert(File.ReadAllText(path)=="3");
        } finally {await driver.Release();File.Delete(path);}
        Console.WriteLine("ASUS worker restored the latest colour after GPU-only startup without a black frame");
    }
    internal static void Recovery()
    {
        string path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".targets");
        var board=new RgbDevice("board","board","",65536);
        var gpu=new RgbDevice("gpu","gpu","",131072);
        var strip=new RgbDevice("strip","strip","",0x11000);
        try {
            var watch=new AuraRecovery(path);
            watch.ObserveDirect([gpu,strip],3,3);
            Assert(watch.Missing==0 && !watch.Due(0,false));
            watch.Observe(3);
            Assert(File.ReadAllText(path)=="3");
            watch=new AuraRecovery(path);
            watch.Observe(2);
            Assert(watch.Missing==1 && watch.Warning.Contains("Motherboard"));
            Assert(!watch.CanReplace(1) && watch.CanReplace(2) && watch.CanReplace(3));
            watch.ObserveDirect([gpu],1,1);
            Assert(watch.Missing==1 && !watch.CanReplace(0));
            Assert(watch.Due(0,true) && !watch.Due(14999,true) && watch.Due(15000,true));
            watch.Observe(2);
            Assert(!watch.Due(30000,true) && watch.Due(45000,true) && watch.Due(105000,true));
            Assert(!watch.Due(220000,true) && watch.Due(225000,true));
            Assert(!watch.NeedsWrite(2) && watch.NeedsWrite(3) && watch.Missing==1);
            watch.Observe(3);
            Assert(!watch.CanReplace(2) && !watch.CanReplace(1) && watch.CanReplace(3));
            Assert(!watch.NeedsWrite(3) && watch.Warning=="" && !watch.Due(300000,false));
            Assert(!watch.NeedsWrite(2) && watch.Missing==1);
            Assert(!watch.NeedsWrite(0) && watch.Missing==3);
            Assert(watch.NeedsWrite(2));
            watch.ObserveDirect([gpu],1,1);
            Assert(watch.Missing==1);
            watch.ObserveDirect([gpu,board],3,3);
            Assert(watch.Missing==0);
            watch.ObserveDirect([gpu,board],3,2);
            Assert(watch.Missing==2);
            watch.ObserveDirect([board,gpu],2,2);
            Assert(watch.Missing==0 && File.ReadAllText(path)=="2");
            watch=new AuraRecovery(path);
            watch.ObserveDirect([gpu],1,1);
            Assert(watch.Missing==0);
            File.WriteAllText(path,"bad");
            watch=new AuraRecovery(path);
            watch.Observe(1);
            Assert(watch.Missing==0 && watch.CanReplace(1));
        } finally {File.Delete(path);}
        var deadline=new AuraDeadline();
        Assert(!deadline.Expired(999999));
        deadline.Set(1000);
        Assert(!deadline.Expired(60999));
        deadline.Set(0);
        Assert(!deadline.Expired(70000));
        deadline.Set(80000);
        Assert(deadline.Expired(140000) && !deadline.Expired(150000));
        var transitions=new List<bool>();
        using var input=new MemoryStream(AuraDriver.SelectedPacket(0x0033FF,0,0,1));
        using var output=new MemoryStream();
        var sdk=new Sdk([new Device(131072,"GPU")]);
        AuraFrames.Run(new BinaryReader(input),new BinaryWriter(output),sdk,()=>false,transitions.Add);
        Assert(transitions.SequenceEqual([true,false,true,false,true,false]) && !sdk.Owned);
        Console.WriteLine("ASUS device recovery, GPU-only direct handoff, SDK deadline, idle and release passed");
    }
    public sealed class Pixel {public uint Color {get;set;}}
    public sealed class Device(uint type,string name,int width=4) {
        public uint Type=>type;
        public string Name=>name;
        public int Width=>width;
        public int Height=>2;
        public List<Pixel> Lights {get;}=Enumerable.Range(0,width*2).Select(_=>new Pixel()).ToList();
        public int Writes;
        public bool Fail;
        public void Apply() {if(Fail) throw new IOException();Writes++;}
    }
    public sealed class Sdk(Device[] devices) {
        public Device[] Enumerate(uint type)=>devices;
        public bool Owned;
        public void SwitchMode()=>Owned=true;
        public void ReleaseControl(uint flags)=>Owned=false;
    }
    static async Task<RgbDevice[]> RunAura(Device[] devices,ulong mask,ulong expected)
    {
        var sdk=new Sdk(devices);
        using var input=new MemoryStream(AuraDriver.SelectedPacket(0,400,100,mask));
        using var output=new MemoryStream();
        AuraFrames.Run(new BinaryReader(input),new BinaryWriter(output),sdk,()=>false,_=>{});
        Assert(!sdk.Owned);
        output.Position=0;
        var inventory=await AuraDriver.Inventory(output,CancellationToken.None);
        Assert(new BinaryReader(output).ReadUInt64()==expected);
        return inventory;
    }
    public static async Task Run()
    {
        var board=new Device(65536,"Board");
        var gpu=new Device(131072,"GPU");
        var ram=new Device(0x70000,"RAM");
        var keys=new Device(0x80000,"Keys");
        Assert((await RunAura([board],1,1)).Length==1 && board.Writes==1);
        Assert((await RunAura([gpu],1,1)).Length==1 && gpu.Writes==1);
        var failed=new Device(0x90000,"Mouse"){Fail=true};
        var list=await RunAura([board,gpu,ram,keys,failed],25,9);
        Assert(board.Writes==2 && gpu.Writes==1 && ram.Writes==0 && keys.Writes==1);
        Assert(keys.Lights[0].Color==keys.Lights[4].Color && keys.Lights[0].Color!=keys.Lights[1].Color);
        var prefs=new RgbDevices();
        string path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json");
        try {
            prefs.Open(path);prefs.Publish(list);
            Assert(!prefs.Enabled(list[2]));
            prefs.Set(list[0],false);
            prefs.Set(list[2],true);
            var loaded=new RgbDevices();
            loaded.Open(path);
            loaded.Conflict=d=>RgbDevices.Reserved(d,true,true);
            Assert(RgbDevices.Mask(list,loaded.Enabled)==26);
            Assert(loaded.Enabled(list[1]) && !loaded.Enabled(list[0]));
            Assert(RgbDevices.Number([list[2],list[2]]).Select(d=>d.Key).Distinct().Count()==2);
        } finally {File.Delete(path);}
        using var xml=new MemoryStream(Encoding.UTF8.GetBytes(
            "<devices><keyboard pid='7' mapping='keyboard'/><mouse pid='8' mapping='mouse'/></devices>"+
            "<deviceid><device id='01234567-89ab-cdef-0123-456789abcdef' row='2' col='8'><devicepid pid='7'/></device></deviceid>"));
        var routes=ChromaDevices.Map(new(){{0xf13,"case"},{7,"keys"},{8,"mouse"}},xml);
        Assert(routes.Length==3 && routes[0].Device==ChromaDevices.Case && routes[1].Specific);
        Assert(routes[2].Device.Key=="mouse" && routes.All(x=>x.Device.Key!="chromalink"));
        var grid=Chroma.ModelGrid(2,8,0,100,0);
        Assert(grid[0].Length==8 && grid[0][1]!=grid[0][0]);
        var live=await ChromaDevices.Discover();
        Console.WriteLine("Local Chroma routes: "+string.Join(", ",live.Select(t=>t.Device.Name)));
        Console.WriteLine("Single/mixed Aura, partial failure, RGB selection persistence, conflicts and mixed Chroma routing passed");
    }
}
