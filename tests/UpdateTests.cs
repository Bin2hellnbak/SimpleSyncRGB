using System.Text.Json;
using System.Security.Cryptography;
using SimpleSyncRGB;

static class UpdateTests
{
    public static async Task Run()
    {
        byte[] bytes=[1,2,3];
        string hash=Convert.ToHexString(SHA256.HashData(bytes));
        Update? Parse(string tag="v2.25.0",bool draft=false,bool prerelease=false,string? digest=null,int size=3)
            => Update.Parse(JsonSerializer.SerializeToElement(new {
                draft,prerelease,tag_name=tag,
                assets=new[]{new {name="SimpleSyncRGB-Setup-x64.exe",size,digest="sha256:"+(digest??hash)}}
            }),new Version("2.24.1.0"));
        foreach(var tag in new[]{"v2.24.1","v2.24.0","v2.25.0-beta","v2.25.0/other","v2.25.0.1","different"})
            if(Parse(tag)!=null) throw new Exception("Unexpected version accepted");
        if(Parse(draft:true)!=null || Parse(prerelease:true)!=null) throw new Exception("Non-stable release accepted");
        foreach(Action action in new Action[]{()=>Parse(digest:"invalid"),()=>Parse(size:0),()=>Parse(size:int.MaxValue)}){
            try{action();throw new Exception("Bad metadata accepted");} catch(InvalidDataException){}
        }
        var valid=Parse()??throw new Exception("Release missing");
        foreach(byte[] sample in new byte[][]{bytes,[1,2],[1,2,3,4],[1,2,4]}){
            using var file=new FileStream(Path.GetTempFileName(),FileMode.Create,FileAccess.Write,FileShare.None,4096,FileOptions.DeleteOnClose);
            try{
                await valid.Verify(new MemoryStream(sample),file,CancellationToken.None);
                if(sample!=bytes) throw new Exception("Bad installer accepted");
            }catch(InvalidDataException) when(sample!=bytes){}
        }
        Console.WriteLine("Update version, stable channel, size, truncation and checksum checks passed");
    }
}
