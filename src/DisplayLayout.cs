using System.Runtime.InteropServices;

namespace KeyShare;

/// <summary>
/// Turns a display off and back on in Windows (like "Disconnect this display" in
/// Display settings), for a monitor that is showing another PC.
///
/// When a monitor switches its input away, Windows on this PC often still thinks it's
/// connected and leaves windows, taskbar buttons and the main-display role on a screen
/// you can't see. Turning it off makes Windows move them to the other displays, as when
/// a cable is unplugged. The full layout (positions, main display) is saved first and
/// put back exactly when the monitor comes back, and also at the next start if
/// KeyShare was closed in between.
/// </summary>
internal static class DisplayLayout
{
    private static PathInfo[]? _savedPaths;
    private static ModeInfo[]? _savedModes;

    /// <summary>The display that's turned off, or null.</summary>
    public static string? OffName { get; private set; }

    /// <summary>Raised when the saved layout changes, with text to keep for the next start ("" = nothing to restore).</summary>
    public static event Action<string>? SavedChanged;

    /// <summary>Turns the named display off. Null on success, otherwise why not.</summary>
    /// <param name="newMain">The display to make main if the one going off was main (null or "": the first other one).</param>
    public static string? TurnOff(string monitorName, string? newMain = null)
    {
        if (OffName != null) return null; // already off
        if (!Query(out var paths, out var modes)) return "Windows didn't report the display layout.";
        string wanted = monitorName.Split(" #")[0];
        int k = Array.FindIndex(paths, p => string.Equals(TargetName(p), wanted, StringComparison.OrdinalIgnoreCase));
        if (k < 0) return $"{monitorName} isn't on in Windows.";
        if (paths.Length < 2) return $"{monitorName} is the only display; leaving it on.";

        // Every other display, with the modes they use, renumbered.
        var keep = paths.Where((_, i) => i != k).ToArray();
        var newModes = new List<ModeInfo>();
        var map = new Dictionary<uint, uint>();
        uint Remap(uint idx)
        {
            if (idx == Invalid || idx >= modes.Length) return Invalid;
            if (!map.TryGetValue(idx, out uint n)) { n = (uint)newModes.Count; map[idx] = n; newModes.Add(modes[idx]); }
            return n;
        }
        for (int i = 0; i < keep.Length; i++)
        {
            keep[i].source.modeInfoIdx = Remap(keep[i].source.modeInfoIdx);
            keep[i].target.modeInfoIdx = Remap(keep[i].target.modeInfoIdx);
        }

        // The main display is the one at (0, 0). If it's the one going off, make the chosen
        // one main (or the first other one).
        uint off = paths[k].source.modeInfoIdx;
        if (off < modes.Length && modes[off].infoType == SourceMode && modes[off].posX == 0 && modes[off].posY == 0)
        {
            int first = -1;
            if (!string.IsNullOrEmpty(newMain))
            {
                string want = newMain.Split(" #")[0];
                int p = Array.FindIndex(keep, x => string.Equals(TargetName(x), want, StringComparison.OrdinalIgnoreCase));
                if (p >= 0 && keep[p].source.modeInfoIdx < newModes.Count) first = (int)keep[p].source.modeInfoIdx;
                else Log.Info($"{newMain} isn't on; letting the first other display be main");
            }
            if (first < 0)
            {
                // The largest other display.
                long bestArea = -1;
                for (int i = 0; i < newModes.Count; i++)
                    if (newModes[i].infoType == SourceMode && (long)newModes[i].width * newModes[i].height > bestArea)
                    { bestArea = (long)newModes[i].width * newModes[i].height; first = i; }
            }
            if (first >= 0)
            {
                int dx = newModes[first].posX, dy = newModes[first].posY;
                for (int i = 0; i < newModes.Count; i++)
                {
                    if (newModes[i].infoType != SourceMode) continue;
                    var m = newModes[i];
                    m.posX -= dx;
                    m.posY -= dy;
                    newModes[i] = m;
                }
            }
        }

        var array = newModes.ToArray();
        int r = SetDisplayConfig((uint)keep.Length, keep, (uint)array.Length, array, SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES);
        if (r != 0) return $"Windows refused (error {r}).";
        _savedPaths = paths;
        _savedModes = modes;
        OffName = monitorName;
        Log.Info($"Turned {monitorName} off in Windows while it shows another PC");
        SavedChanged?.Invoke(Serialize(monitorName, paths, modes));
        return null;
    }

    /// <summary>
    /// Makes another display the main one (as "Make this my main display" in Display settings),
    /// keeping <paramref name="monitorName"/> on. The layout is saved first; <see cref="TurnBackOn"/>
    /// puts it back. Null on success, otherwise why not.
    /// </summary>
    /// <param name="newMain">The display to make main ("": the largest other one).</param>
    public static string? MakeOtherMain(string monitorName, string newMain)
    {
        if (OffName != null) return null; // already changed
        if (!Query(out var paths, out var modes)) return "Windows didn't report the display layout.";
        string wanted = monitorName.Split(" #")[0];
        int k = Array.FindIndex(paths, p => string.Equals(TargetName(p), wanted, StringComparison.OrdinalIgnoreCase));
        if (k < 0) return $"{monitorName} isn't on in Windows.";
        uint mine = paths[k].source.modeInfoIdx;
        if (mine >= modes.Length || modes[mine].posX != 0 || modes[mine].posY != 0) return null; // it isn't the main display anyway

        int target = PickMain(paths, modes, k, newMain);
        if (target < 0) return "there's no other display to make main.";
        var newModes = (ModeInfo[])modes.Clone();
        int dx = newModes[target].posX, dy = newModes[target].posY;
        for (int i = 0; i < newModes.Length; i++)
        {
            if (newModes[i].infoType != SourceMode) continue;
            newModes[i].posX -= dx;
            newModes[i].posY -= dy;
        }
        int r = SetDisplayConfig((uint)paths.Length, paths, (uint)newModes.Length, newModes, SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES);
        if (r != 0) return $"Windows refused (error {r}).";
        _savedPaths = paths;
        _savedModes = modes;
        OffName = monitorName;
        Log.Info($"Made another display main while {monitorName} shows another PC");
        SavedChanged?.Invoke(Serialize(monitorName, paths, modes));
        return null;
    }

    /// <summary>The source-mode index of the display to make main: the named one, else the largest other one.</summary>
    private static int PickMain(PathInfo[] paths, ModeInfo[] modes, int except, string newMain)
    {
        int best = -1;
        long bestArea = -1;
        string want = newMain.Split(" #")[0];
        for (int i = 0; i < paths.Length; i++)
        {
            uint idx = paths[i].source.modeInfoIdx;
            if (i == except || idx >= modes.Length || modes[idx].infoType != SourceMode) continue;
            if (want.Length > 0 && string.Equals(TargetName(paths[i]), want, StringComparison.OrdinalIgnoreCase)) return (int)idx;
            long area = (long)modes[idx].width * modes[idx].height;
            if (area > bestArea) { bestArea = area; best = (int)idx; }
        }
        return best;
    }

    /// <summary>Puts the saved layout back (the display on again). Null on success, otherwise why not.</summary>
    public static string? TurnBackOn()
    {
        if (_savedPaths == null || _savedModes == null) return null;
        int r = SetDisplayConfig((uint)_savedPaths.Length, _savedPaths, (uint)_savedModes.Length, _savedModes,
            SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);
        string? problem = null;
        if (r != 0)
        {
            // The saved layout no longer fits (displays changed meanwhile): at least extend to all displays.
            int r2 = SetDisplayConfig(0, null, 0, null, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
            problem = r2 == 0 ? null : $"Windows refused (errors {r} and {r2}). Press Win+P and choose Extend.";
            Log.Info($"Restoring the saved display layout failed ({r}); extended to all displays instead ({r2})");
        }
        else Log.Info($"Put the display layout back for {OffName}");
        _savedPaths = null;
        _savedModes = null;
        OffName = null;
        SavedChanged?.Invoke("");
        return problem;
    }

    /// <summary>At start: a display KeyShare turned off before it closed goes back on.</summary>
    public static void RestoreSaved(string saved)
    {
        if (saved.Length == 0 || !Deserialize(saved, out var name, out var paths, out var modes)) return;
        _savedPaths = paths;
        _savedModes = modes;
        OffName = name;
        Log.Info($"{name} was left off when KeyShare closed; turning it back on");
        TurnBackOn();
    }

    // ---- Keeping the layout over a restart ---------------------------------------------

    private static string Serialize(string name, PathInfo[] paths, ModeInfo[] modes) =>
        string.Join("|", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(name)),
            Convert.ToBase64String(MemoryMarshal.AsBytes(paths.AsSpan())),
            Convert.ToBase64String(MemoryMarshal.AsBytes(modes.AsSpan())));

    private static bool Deserialize(string s, out string name, out PathInfo[] paths, out ModeInfo[] modes)
    {
        name = "";
        paths = [];
        modes = [];
        try
        {
            var parts = s.Split('|');
            if (parts.Length != 3) return false;
            name = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[0]));
            paths = MemoryMarshal.Cast<byte, PathInfo>(Convert.FromBase64String(parts[1])).ToArray();
            modes = MemoryMarshal.Cast<byte, ModeInfo>(Convert.FromBase64String(parts[2])).ToArray();
            return paths.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    // ---- Windows API ---------------------------------------------------------------------
#pragma warning disable CS0649, CS0169
    private const uint Invalid = 0xFFFFFFFF;
    private const uint SourceMode = 1; // DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE
    private const uint QDC_ONLY_ACTIVE_PATHS = 2;
    private const uint SDC_TOPOLOGY_EXTEND = 0x4, SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x20, SDC_APPLY = 0x80,
        SDC_SAVE_TO_DATABASE = 0x200, SDC_ALLOW_CHANGES = 0x400;

    private static bool Query(out PathInfo[] paths, out ModeInfo[] modes)
    {
        paths = [];
        modes = [];
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0) return false;
        paths = new PathInfo[np];
        modes = new ModeInfo[nm];
        if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return false;
        Array.Resize(ref paths, (int)np);
        Array.Resize(ref modes, (int)nm);
        return true;
    }

    private static string TargetName(PathInfo path)
    {
        var target = new TargetDeviceName();
        target.header.type = 2; // DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME
        target.header.size = (uint)Marshal.SizeOf<TargetDeviceName>();
        target.header.adapterLow = path.target.adapterLow;
        target.header.adapterHigh = path.target.adapterHigh;
        target.header.id = path.target.id;
        return DisplayConfigGetDeviceInfo(ref target) == 0 ? target.monitorFriendlyDeviceName ?? "" : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathSource { public uint adapterLow; public int adapterHigh; public uint id, modeInfoIdx, statusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathTarget
    {
        public uint adapterLow;
        public int adapterHigh;
        public uint id, modeInfoIdx, outputTechnology, rotation, scaling, refreshNumerator, refreshDenominator, scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo { public PathSource source; public PathTarget target; public uint flags; } // 72 bytes

    /// <summary>DISPLAYCONFIG_MODE_INFO (64 bytes); for a source mode, the union holds width, height, pixel format, position.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo
    {
        [FieldOffset(0)] public uint infoType;
        [FieldOffset(4)] public uint id;
        [FieldOffset(8)] public uint adapterLow;
        [FieldOffset(12)] public int adapterHigh;
        [FieldOffset(16)] public uint width;
        [FieldOffset(20)] public uint height;
        [FieldOffset(24)] public uint pixelFormat;
        [FieldOffset(28)] public int posX;
        [FieldOffset(32)] public int posY;
        [FieldOffset(56)] public ulong tail; // keeps the size and 8-byte alignment of the native union
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader { public uint type, size, adapterLow; public int adapterHigh; public uint id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetDeviceName
    {
        public DeviceInfoHeader header;
        public uint flags, outputTechnology;
        public ushort edidManufactureId, edidProductCodeId;
        public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PathInfo[] paths, ref uint numModes, [Out] ModeInfo[] modes, IntPtr topology);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint numPaths, [In] PathInfo[]? paths, uint numModes, [In] ModeInfo[]? modes, uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName request);
#pragma warning restore CS0649, CS0169
}
