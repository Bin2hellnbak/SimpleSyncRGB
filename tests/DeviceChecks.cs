using SimpleSyncRGB;
using System.Text;

static class DeviceChecks
{
    static void Assert(bool pass) {if(!pass) throw new Exception("RGB inventory regression");}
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
        AuraFrames.Run(new BinaryReader(input),new BinaryWriter(output),sdk,()=>false);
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
