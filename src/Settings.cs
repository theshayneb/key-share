using System.Text.Json;
using Microsoft.Win32;

namespace KeyShare;

internal sealed class Settings
{
    public bool IsHost { get; set; } = true;
    public string HostCode { get; set; } = "";
    public Side OtherSide { get; set; } = Side.Right;
    public string JoinCode { get; set; } = "";
    public string JoinAddress { get; set; } = "";
    /// <summary>"ip:port|name" of the host this PC last connected to, tried first when reconnecting.</summary>
    public string JoinLastHost { get; set; } = "";
    public bool ShareClipboard { get; set; } = true;
    public bool StayAwakeTogether { get; set; } = true;
    public bool FixTaskbarOnDisplayChange { get; set; } = true;
    /// <summary>How: false = switch a taskbar setting off and on (quick), true = restart the taskbar (Explorer).</summary>
    public bool FixTaskbarByRestart { get; set; }
    /// <summary>Where each joined PC sits, by PC name: "Left:1" is next to this screen on the left, "Left:2" beyond that.</summary>
    public Dictionary<string, string> Places { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // ---- Monitor input switching (DDC/CI) ----
    /// <summary>The monitor that switches inputs, by its own name; "" = this PC's main display, pinned on first use.</summary>
    public string MonitorName { get; set; } = "";
    /// <summary>Input code to switch that monitor to when control comes back to this PC (0 = leave it).</summary>
    public int MonitorHomeInput { get; set; } = 0x0F; // DisplayPort 1
    /// <summary>Input code per joined PC, for when control moves to it (missing or 0 = leave the monitor alone).</summary>
    public Dictionary<string, int> MonitorPcInputs { get; set; } = new(StringComparer.OrdinalIgnoreCase) { ["CSF-L-032"] = 0x11 }; // HDMI 1
    public int MonitorKeyMods { get; set; }
    public int MonitorKeyVk { get; set; }
    public int MonitorKeyButton { get; set; }
    /// <summary>While the monitor shows another PC, turn it off in Windows here (windows and taskbar move to the other screens).</summary>
    // Renamed from TurnOffMonitorWhenAway (which was on by default) so everyone starts with it
    // off again: on one setup it left the main display and taskbar out of reach.
    public bool TurnOffMonitorWhenAway2 { get; set; }

    /// <summary>
    /// While the monitor shows another PC: 0 = leave everything, 1 = move this PC's windows
    /// and the main display to another screen, 2 = turn the monitor off in Windows.
    /// </summary>
    public int AwayMode { get; set; }

    /// <summary>
    /// Switch the monitor automatically when control moves to or from a PC with an input set.
    /// Off: the inputs only say which input is whose, and the input key or tray menu switch.
    /// </summary>
    public bool MonitorAutoSwitch { get; set; }
    /// <summary>Which display becomes main while that one is off ("" = Windows' first other display).</summary>
    public string MainWhileAway { get; set; } = "";
    /// <summary>The display layout to put back if KeyShare closed while a display was off ("" = none).</summary>
    public string DisplayLayoutSaved { get; set; } = "";
    public int RotateKeyMods { get; set; }
    public int RotateKeyVk { get; set; }

    /// <summary>The key that turns the screen under the mouse between landscape and portrait, or null if none.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SwitchKey? RotateKey
    {
        get { var k = new SwitchKey(RotateKeyMods, RotateKeyVk, 0); return k.IsValid ? k : null; }
        set { RotateKeyMods = value?.Mods ?? 0; RotateKeyVk = value?.Vk ?? 0; }
    }

    /// <summary>The key that steps the monitor through its inputs, or null if none is set.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SwitchKey? MonitorKey
    {
        get { var k = new SwitchKey(MonitorKeyMods, MonitorKeyVk, MonitorKeyButton); return k.IsValid ? k : null; }
        set { MonitorKeyMods = value?.Mods ?? 0; MonitorKeyVk = value?.Vk ?? 0; MonitorKeyButton = value?.Button ?? 0; }
    }
    public int SwitchMods { get; set; } = SwitchKey.Default.Mods;
    public int SwitchVk { get; set; } = SwitchKey.Default.Vk;
    public int SwitchButton { get; set; } = SwitchKey.Default.Button;

    [System.Text.Json.Serialization.JsonIgnore]
    public SwitchKey SwitchKey
    {
        get { var k = new SwitchKey(SwitchMods, SwitchVk, SwitchButton); return k.IsValid ? k : SwitchKey.Default; }
        set { SwitchMods = value.Mods; SwitchVk = value.Vk; SwitchButton = value.Button; }
    }
    /// <summary>Was sharing/connected when the app closed; resume on next start.</summary>
    public bool Running { get; set; }

    private static readonly string FilePath = Path.Combine(Log.Dir, "settings.json");

    public static Settings Load()
    {
        Settings s;
        try
        {
            s = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings()
                : new Settings();
        }
        catch (Exception ex)
        {
            Log.Error("Reading settings", ex);
            s = new Settings();
        }
        if (!Protocol.IsValidCode(Protocol.Normalize(s.HostCode))) s.HostCode = Protocol.NewCode();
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

    // ---- Start with Windows (per-user Run key, no admin needed) ----------

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "KeyShare";

    public static bool StartsWithWindows
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunValue) is string;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --minimized");
            else k.DeleteValue(RunValue, false);
        }
    }
}
