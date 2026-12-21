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

    public async Task Install(Func<bool> ready,CancellationToken token) {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var client=Client();
        string url=$"https://github.com/{Repository}/releases/download/v{Version}/{Setup}";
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
                WorkingDirectory=folder,UseShellExecute=false,
                Arguments="/SILENT /NORESTART /SIMPLESYNCRGBUPDATE=1"
            }) ?? throw new InvalidOperationException();
            await setup.WaitForExitAsync(token);
            if(setup.ExitCode!=0) throw new InvalidOperationException();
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
