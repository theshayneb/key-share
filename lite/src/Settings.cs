using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace KeyShareLite;

/// <summary>KeyShare Lite's settings, in %APPDATA%\KeyShareLite\settings.json.</summary>
internal sealed class Settings
{
    public bool IsHost { get; set; } = true;
    public string HostCode { get; set; } = "";
    /// <summary>Where PCs that join for the first time go.</summary>
    public Side OtherSide { get; set; } = Side.Left;
    public string JoinCode { get; set; } = "";
    public string JoinAddress { get; set; } = "";
    /// <summary>"ip:port|name" of the host this PC last connected to, tried first when reconnecting.</summary>
    public string JoinLastHost { get; set; } = "";
    /// <summary>Was sharing or joined when it closed: carry on at the next start.</summary>
    public bool Running { get; set; }
    public int SwitchMods { get; set; } = SwitchKey.Default.Mods;
    public int SwitchVk { get; set; } = SwitchKey.Default.Vk;
    public int SwitchButton { get; set; } = SwitchKey.Default.Button;
    /// <summary>Where each joined PC sits, by name: "Left:1" is next to this screen on the left, "Left:2" beyond it.</summary>
    public Dictionary<string, string> Places { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public SwitchKey SwitchKey
    {
        get { var k = new SwitchKey(SwitchMods, SwitchVk, SwitchButton); return k.IsValid ? k : SwitchKey.Default; }
        set { SwitchMods = value.Mods; SwitchVk = value.Vk; SwitchButton = value.Button; }
    }

    private static readonly string FilePath = Path.Combine(Log.Dir, "settings.json");

    public static Settings Load()
    {
        Settings s;
        try
        {
            s = File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings() : new Settings();
        }
        catch (Exception ex)
        {
            Log.Error("Reading settings", ex);
            s = new Settings();
        }
        if (!Protocol.IsValidCode(Protocol.Normalize(s.HostCode))) s.HostCode = Protocol.NewCode();
        s.Places = new Dictionary<string, string>(s.Places, StringComparer.OrdinalIgnoreCase);
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Log.Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Log.Error("Saving settings", ex);
        }
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "KeyShareLite";

    public static bool StartsWithWindows
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(RunValue) is string; }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --minimized");
            else k.DeleteValue(RunValue, false);
        }
    }
}
