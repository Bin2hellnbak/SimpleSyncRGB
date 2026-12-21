using System.Xml;
using System.Globalization;
using Windows.Devices.Enumeration;

namespace SimpleSyncRGB;

sealed record ChromaTarget(RgbDevice Device,string Channel,int Rows=0,int Columns=0)
{
    public bool Specific=>Device.Key.StartsWith("devid=",StringComparison.Ordinal);
}

static class ChromaDevices
{
    internal static readonly string[] Channels=["keyboard","mouse","headset","mousepad","keypad","chromalink"];
    internal static readonly RgbDevice Case=new("o11d","Lian Li O11 Dynamic","64 LEDs · Direct USB");
    const int CasePid=0x0f13;

    internal static async Task<ChromaTarget[]> Discover()
    {
        var hids=await DeviceInformation.FindAllAsync("System.Devices.InterfaceClassGuid:=\"{4D1E55B2-F16F-11CF-88CB-001111000030}\"");
        var connected=new Dictionary<int,string>();
        const string prefix=@"\\?\HID#VID_1532&PID_";
        foreach(var h in hids) {
            if(!h.Id.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) ||
                h.Id.Length<prefix.Length+4 || !int.TryParse(h.Id.AsSpan(prefix.Length,4),NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture,out int pid)) continue;
            if(!connected.ContainsKey(pid) || h.Name.Contains("Razer",StringComparison.OrdinalIgnoreCase))
                connected[pid]=RgbDevices.Clean(h.Name);
        }
        string file=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"Razer Chroma SDK","Devices.xml");
        try {
            using var input=File.OpenRead(file);
            return Map(connected,input);
        } catch(Exception ex) when(ex is XmlException or IOException or UnauthorizedAccessException) {
            return Map(connected,null);
        }
    }

    // The SDK ships two XML fragments. Read only PID mappings, GUIDs and grid
    // dimensions. Never load the plug-ins or use paths found in the catalog.
    internal static ChromaTarget[] Map(Dictionary<int,string> connected,Stream? catalog)
    {
        var groups=new Dictionary<int,string>();
        var models=new Dictionary<int,(Guid Id,int Rows,int Cols)>();
        if(catalog!=null) {
            using var reader=XmlReader.Create(catalog,new XmlReaderSettings{ConformanceLevel=ConformanceLevel.Fragment,
                XmlResolver=null,DtdProcessing=DtdProcessing.Prohibit,MaxCharactersInDocument=2097152});
            Guid guid=default;
            int rows=0,cols=0;
            while(reader.Read()) {
                if(reader.NodeType==XmlNodeType.EndElement && reader.Name=="device") guid=default;
                if(reader.NodeType!=XmlNodeType.Element) continue;
                if(reader.Name=="device") {
                    Guid.TryParse(reader.GetAttribute("id"),out guid);
                    int.TryParse(reader.GetAttribute("row"),out rows);
                    int.TryParse(reader.GetAttribute("col"),out cols);
                }
                if(!int.TryParse(reader.GetAttribute("pid"),out int pid)) continue;
                var channel=reader.GetAttribute("mapping");
                if(channel=="mousemat") channel="mousepad";
                if(channel!=null && Channels.Contains(channel)) groups[pid]=channel;
                if(reader.Name=="devicepid" && guid!=default && rows is >=1 and <=30 && cols is >=1 and <=30)
                    models[pid]=(guid,rows,cols);
            }
        }
        var list=new List<ChromaTarget>();
        bool direct=connected.ContainsKey(CasePid);
        if(direct) list.Add(new(Case,"chromalink"));
        var others=connected.Keys.Where(p=>p!=CasePid).Order().ToArray();
        // Never send broad Chroma Link effects over the direct case frames.
        bool unknown=!direct && others.Length==0 || others.Any(p=>!groups.ContainsKey(p) && !models.ContainsKey(p));
        foreach(string channel in Channels) {
            var members=others.Where(p=>groups.GetValueOrDefault(p,"chromalink")==channel).ToArray();
            bool reserved=direct && channel=="chromalink";
            if((unknown || members.Any(p=>!models.ContainsKey(p))) && !reserved) {
                string name=channel switch {"mousepad"=>"Mouse mat","chromalink"=>"Chroma Link",_=>char.ToUpperInvariant(channel[0])+channel[1..]};
                string label=members.Length==1 && connected[members[0]].Contains("Razer",StringComparison.OrdinalIgnoreCase)
                    ? connected[members[0]] : name;
                list.Add(new(new(channel,label,name+" · Shared Chroma channel"),channel));
            } else foreach(int pid in members.Where(models.ContainsKey)) {
                var model=models[pid];
                string key="devid="+model.Id.ToString("D");
                if(list.Any(t=>t.Device.Key==key)) continue;
                string name=connected[pid];
                list.Add(new(new(key,name.Length>0?name:"Razer "+channel,$"{model.Rows} × {model.Cols} · Chroma model"),channel,model.Rows,model.Cols));
            }
        }
        return list.ToArray();
    }
}
