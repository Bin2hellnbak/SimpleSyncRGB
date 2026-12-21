using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleSyncRGB;

sealed record Update(Version Version, long Size, string Digest)
{
    public static readonly Version Current = typeof(Update).Assembly.GetName().Version!;
    const string Setup = "SimpleSyncRGB-Setup-x64.exe";
    const string Repository = "Bin2hellnbak/SimpleSyncRGB";
    const string Latest = "https://github.com/" + Repository + "/releases/latest/download/SimpleSyncRGB-update.json";
    static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SimpleSyncRGB");
    static readonly string Disabled = Path.Combine(Data,"updates.disabled");
    public static bool Installed {
        get {
            using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();
            return File.Exists(Path.Combine(AppContext.BaseDirectory,"unins000.exe")) &&
                !new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
    }
    public static bool Automatic {
        get => !File.Exists(Disabled);
        set {
            Directory.CreateDirectory(Data);
            if(value) File.Delete(Disabled);
            else File.WriteAllText(Disabled,"");
        }
    }

    static HttpClient Client() {
        var client=new HttpClient {MaxResponseContentBufferSize=1024*1024,Timeout=TimeSpan.FromSeconds(30)};
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SimpleSyncRGB/"+Current.ToString(3));
        return client;
    }

    internal static Update? Parse(JsonElement release,Version current) {
        string tag=release.GetProperty("tag_name").GetString()??"";
        if(release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean() ||
           !tag.StartsWith('v') || !Version.TryParse(tag[1..],out var version) || version.Build<0 ||
           "v"+version.ToString(3)!=tag || version<=current) return null;
        var asset=release.GetProperty("assets").EnumerateArray().Single(a=>a.GetProperty("name").GetString()==Setup);
        var digest=asset.GetProperty("digest").GetString();
        long size=asset.GetProperty("size").GetInt64();
        if(size is <=0 or > 134217728 || digest is not { Length:71 } ||
            !digest.StartsWith("sha256:",StringComparison.Ordinal) || !digest[7..].All(Uri.IsHexDigit))
            throw new InvalidDataException();
        return new(version,size,digest[7..]);
    }

    public static async Task<Update?> Check(CancellationToken token) {
        using var client=Client();
        using var json=JsonDocument.Parse(await client.GetByteArrayAsync(Latest,token));
        return Parse(json.RootElement,Current);
    }

    internal async Task Verify(Stream source,FileStream target,CancellationToken token) {
        byte[] buffer=new byte[81920];
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total=0;
        int read;
        while((read=await source.ReadAsync(buffer,token))!=0){
            total+=read;
            if(total>Size) throw new InvalidDataException();
            hash.AppendData(buffer,0,read);
            await target.WriteAsync(buffer.AsMemory(0,read),token);
        }
        if(total!=Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(Digest,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }

    // Only this specific, previously reviewed helper can request elevation.
    // Never use a remote update manifest or a user-provided path for the service.
    internal static readonly Update AuraPackage=new(new Version(1,2,0),2088054,
        "285A9E6C34AC327D7098B9CB5F24C83B671400741A6AA3B68A9B1DFB5BC52CD9");
    const string AuraFile="SimpleSyncRGB-Aura-Setup.exe";
    internal static bool HasAuraService {
        get {
            try {
                using var key=Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\DeskLinkAura");
                return key!=null;
            } catch(Exception ex) when(ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) {
                // Never offer to replace a service we cannot inspect.
                return true;
            }
        }
    }

    internal static bool HasAuraSdk {
        get {
            try {
                using var registry=Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine,
                    Microsoft.Win32.RegistryView.Registry32);
                using var key=registry.OpenSubKey(@"SOFTWARE\Classes\CLSID\{05921124-5057-483E-A037-E9497B523590}\InprocServer32");
                var path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"ASUS","AuraSDK","AuraSdk_x86.dll");
                return key?.GetValue("") is string registered && String.Equals(registered,path,StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(path);
            } catch(Exception ex) when(ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) {
                return false;
            }
        }
    }

    public static Task InstallAura(CancellationToken token)=>
        AuraPackage.RunInstaller(()=>HasAuraSdk && !HasAuraService,token,true);

    public Task Install(Func<bool> ready,CancellationToken token)=>RunInstaller(ready,token,false);

    async Task RunInstaller(Func<bool> ready,CancellationToken token,bool aura) {
        if(aura && (!ReferenceEquals(this,AuraPackage) || !ready() || !Installed)) throw new InvalidOperationException();
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var client=Client();
        string url=$"https://github.com/{Repository}/releases/download/v{Version}/{(aura?AuraFile:Setup)}";
        using var response=await client.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
        response.EnsureSuccessStatusCode();
        if(response.RequestMessage?.RequestUri?.Scheme!="https") throw new InvalidDataException();
        string folder=Path.Combine(Data,"Updates");
        Directory.CreateDirectory(folder);
        string path=Path.Combine(folder,Guid.NewGuid().ToString("N")+".exe");
        try {
            await using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true))
                await Verify(await response.Content.ReadAsStreamAsync(deadline.Token),output,deadline.Token);
            using var held=File.OpenRead(path);
            if(!Convert.ToHexString(await SHA256.HashDataAsync(held,deadline.Token)).Equals(Digest,StringComparison.OrdinalIgnoreCase)
                || !ready() || !Installed) throw new InvalidOperationException();
            token.ThrowIfCancellationRequested();
            using var setup=Process.Start(new ProcessStartInfo(path) {
                WorkingDirectory=folder,UseShellExecute=aura,Verb=aura?"runas":"",
                Arguments=aura?"/SILENT /NORESTART":"/SILENT /NORESTART /SIMPLESYNCRGBUPDATE=1"
            }) ?? throw new InvalidOperationException();
            await setup.WaitForExitAsync(token);
            if(setup.ExitCode!=0 || (aura && !HasAuraService)) throw new InvalidOperationException();
        } finally {try { File.Delete(path); } catch(IOException) {}}
    }

    public static void Clean() {
        try {
            var folder=Path.Combine(Data,"Updates");
            if(!Directory.Exists(folder)) return;
            foreach(var path in Directory.EnumerateFiles(folder,"*.exe"))
                if(Guid.TryParseExact(Path.GetFileNameWithoutExtension(path),"N",out _) &&
                    File.GetLastWriteTimeUtc(path)<DateTime.UtcNow.AddMinutes(-5))
                    File.Delete(path);
        } catch(Exception e) when(e is IOException or UnauthorizedAccessException) {}
    }
}
