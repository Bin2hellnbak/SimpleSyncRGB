using Microsoft.Win32;
using System.Text.Json;
using Windows.UI.ViewManagement;
using System.Runtime.InteropServices;

namespace SimpleSyncRGB;

record Light(bool Enabled, int Level, int R, int G, int B, bool Accent, int Effect);
static class Lighting
{
#if TESTING
    public static readonly string Path = @"Software\DeskLinkTest_" + Guid.NewGuid().ToString("N");
#else
    const string Path = @"Software\Microsoft\Lighting";

#endif
    public static Light Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Path) ?? throw new IOException("Dynamic Lighting settings unavailable");
        int Value(string name) => key.GetValue(name) is int n ? n : throw new IOException(name + " missing");
        int color = Value("Color");
        bool accent = Value("UseSystemAccentColor") != 0;
        if (accent)
        {
            var c = new UISettings().GetColorValue(UIColorType.Accent);
            color = c.R | c.G << 8 | c.B << 16;
        }
        return new(Value("AmbientLightingEnabled") != 0, Math.Clamp(Value("Brightness"),0,100),
            color & 255, color >> 8 & 255, color >> 16 & 255, accent, Value("EffectType"));
    }

    public static Dictionary<string,int> Parse(string payload)
    {
        using var doc = JsonDocument.Parse(payload, new() { MaxDepth = 4 });
        var root = doc.RootElement;
        var values = new Dictionary<string,int>();
        if (root.TryGetProperty("state", out var state))
            values["AmbientLightingEnabled"] = state.GetString() switch {
                "ON" => 1, "OFF" => 0, _ => throw new JsonException()
            };
        if (root.TryGetProperty("brightness", out var level))
            values["Brightness"] = level.TryGetInt32(out int n) && n is >= 0 and <= 100 ? n : throw new JsonException();
        if (root.TryGetProperty("color", out var rgb))
        {
            int Channel(string name) => rgb.GetProperty(name).GetByte();
            values["Color"] = unchecked((int)0xff000000) | Channel("r") | Channel("g") << 8 | Channel("b") << 16;
            values["UseSystemAccentColor"] = 0;
            values["EffectType"] = 0;
        }
        if (values.Count == 0) throw new JsonException();
        return values;
    }

    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr hwnd,uint msg,IntPtr w,string l,uint flags,uint timeout,out IntPtr result);

    public static void Apply(string payload)
    {
        var values = Parse(payload);
        using var key = Registry.CurrentUser.OpenSubKey(Path,true) ?? throw new IOException();
        using var devices = key.OpenSubKey("Devices");
        void Update(RegistryKey target)
        {
            foreach (var pair in values)
                if (target.GetValue(pair.Key) is int old && old != pair.Value)
                    target.SetValue(pair.Key,pair.Value,RegistryValueKind.DWord);
        }
        if (devices != null)
            foreach (string name in devices.GetSubKeyNames())
            {
                using var device = devices.OpenSubKey(name,true);
                if (device != null) Update(device);
            }
        Update(key);
#if !TESTING
        SendMessageTimeout(0xffff,0x1a,0,Path,2,100,out _);
#endif
        foreach (var pair in values)
            if (!Equals(key.GetValue(pair.Key),pair.Value)) throw new IOException("Setting did not persist");
    }
}
