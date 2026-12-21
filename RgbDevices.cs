using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SimpleSyncRGB;

sealed record RgbDevice(string Key,string Name,string Detail,uint Kind=0,bool Default=true);

interface IDeviceDriver
{
    RgbDevices Devices {get;}
}

// Local to one user and driver. Never export hardware identifiers in HA state.
sealed class RgbDevices
{
    string? file;
    volatile Dictionary<string,bool> choices=new();
    volatile RgbDevice[] devices=[];
    public RgbDevice[] Items=>devices;
    public Func<RgbDevice,string?> Conflict=_=>null;
    public bool HasOverrides=>choices.Count!=0;
    public void Open(string path)
    {
        file=path;
        try {
            if(File.Exists(path) && new FileInfo(path).Length<=65536)
                choices=JsonSerializer.Deserialize<Dictionary<string,bool>>(File.ReadAllBytes(path))??new();
        } catch(Exception ex) when(ex is IOException or JsonException or UnauthorizedAccessException) {}
    }

    public static string Id(string identity)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
    public static string Clean(string name)=>new(name.Where(c=>!char.IsControl(c) && char.GetUnicodeCategory(c)!=System.Globalization.UnicodeCategory.Format).Take(80).ToArray());
    public static RgbDevice[] Number(IEnumerable<RgbDevice> source)
    {
        var keys=new Dictionary<string,int>();
        var names=new Dictionary<string,int>();
        int Count(Dictionary<string,int> dict,string key)=>dict[key]=dict.GetValueOrDefault(key)+1;
        return source.Select(x=>{
            int n=Count(names,x.Name),k=Count(keys,x.Key);
            return x with {Key=k==1?x.Key:x.Key+"-"+k,Name=n==1?x.Name:x.Name+" ("+n+")"};
        }).ToArray();
    }
    public void Publish(RgbDevice[] items)
    {
        if(!items.SequenceEqual(devices)) devices=items;
    }
    public bool Enabled(RgbDevice d)=>choices.GetValueOrDefault(d.Key,d.Default) && Conflict(d)==null;
    public void Set(RgbDevice d,bool on)
    {
        if(!devices.Contains(d) || Conflict(d)!=null) throw new InvalidOperationException();
        var next=new Dictionary<string,bool>(choices);
        if(on==d.Default) next.Remove(d.Key); else next[d.Key]=on;
        if(file!=null) {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp=file+".tmp";
            File.WriteAllBytes(temp,JsonSerializer.SerializeToUtf8Bytes(next));
            File.Move(temp,file,true);
        }
        choices=next;
    }

    public static string? Reserved(RgbDevice d,bool icue,bool razer)
    {
        if(icue && ((d.Kind>>16)==7 || d.Name.Contains("Corsair",StringComparison.OrdinalIgnoreCase))) return "Managed by iCUE";
        if(razer && (d.Name.Contains("Razer",StringComparison.OrdinalIgnoreCase) ||
            d.Name.Contains("Chroma",StringComparison.OrdinalIgnoreCase))) return "Managed by Chroma";
        return null;
    }
    public static ulong Mask(RgbDevice[] list,Func<RgbDevice,bool> include)
    {
        if(list.Length>64) throw new InvalidDataException();
        ulong bits=0;
        for(int i=0;i<list.Length;i++) if(include(list[i])) bits|=1UL<<i;
        return bits;
    }
}
