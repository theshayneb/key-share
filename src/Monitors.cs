using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace KeyShare;

/// <summary>A connected monitor: its name (from the monitor itself), Windows device and handle.</summary>
internal sealed record MonitorInfo(string Name, string Device, IntPtr Handle, bool Primary)
{
    public override string ToString() => Primary ? $"{Name} (main display)" : Name;
}

/// <summary>
/// Talks to monitors over DDC/CI (the standard way PCs change monitor settings
/// through the video cable): input source, brightness and so on. All calls go
/// through one background thread, since monitors answer slowly (tens of ms, and
/// about a second for the list of what they support).
/// </summary>
internal static class Monitors
{
    public const byte InputSource = 0x60;

    private static readonly BlockingCollection<Action> Work = new();
    private static readonly ConcurrentDictionary<string, string> CapsCache = new(StringComparer.OrdinalIgnoreCase);

    static Monitors()
    {
        new Thread(() =>
        {
            foreach (var job in Work.GetConsumingEnumerable())
            {
                try { job(); }
                catch (Exception ex) { Log.Error("Monitor control", ex); }
            }
        }) { IsBackground = true, Name = "monitor control" }.Start();
    }

    /// <summary>Runs <paramref name="f"/> on the monitor thread.</summary>
    public static Task<T> Run<T>(Func<T> f)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Work.Add(() =>
        {
            try { done.SetResult(f()); }
            catch (Exception ex) { done.SetException(ex); }
        });
        return done.Task;
    }

    // ---- Which monitors are there -------------------------------------------

    /// <summary>The monitors Windows shows right now, named as the monitors name themselves.</summary>
    public static List<MonitorInfo> List()
    {
        var names = FriendlyNames();
        var list = new List<MonitorInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr dc, ref Native.RECT bounds, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref mi))
            {
                string name = names.TryGetValue(mi.szDevice, out var n) && n.Length > 0 ? n : mi.szDevice.TrimStart('\\', '.');
                list.Add(new MonitorInfo(name, mi.szDevice, h, (mi.dwFlags & 1) != 0));
            }
            return true;
        }, IntPtr.Zero);

        // Two identical monitors: tell them apart.
        foreach (var group in list.GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            int i = 1;
            foreach (var m in group.ToList())
                list[list.IndexOf(m)] = m with { Name = $"{m.Name} #{i++}" };
        }
        return list;
    }

    public static MonitorInfo? Find(string name) =>
        List().FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Windows device (\\.\DISPLAY1) to the monitor's own name (from its EDID).</summary>
    private static Dictionary<string, string> FriendlyNames()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0) return result;
            var paths = new PathInfo[np];
            var modes = new ModeInfo[nm];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return result;
            for (int i = 0; i < np; i++)
            {
                var source = new SourceDeviceName();
                source.header.type = 1; // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
                source.header.size = (uint)Marshal.SizeOf<SourceDeviceName>();
                source.header.adapterId = paths[i].source.adapterId;
                source.header.id = paths[i].source.id;
                var target = new TargetDeviceName();
                target.header.type = 2; // DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME
                target.header.size = (uint)Marshal.SizeOf<TargetDeviceName>();
                target.header.adapterId = paths[i].target.adapterId;
                target.header.id = paths[i].target.id;
                if (DisplayConfigGetDeviceInfo(ref source) == 0 && DisplayConfigGetDeviceInfo(ref target) == 0)
                    result.TryAdd(source.viewGdiDeviceName, target.monitorFriendlyDeviceName ?? "");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Reading monitor names", ex);
        }
        return result;
    }

    // ---- DDC/CI -----------------------------------------------------------------

    private static T WithPhysical<T>(MonitorInfo m, Func<IntPtr, T> f, T otherwise)
    {
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(m.Handle, out uint count) || count == 0) return otherwise;
        var phys = new PHYSICAL_MONITOR[count];
        if (!GetPhysicalMonitorsFromHMONITOR(m.Handle, count, phys)) return otherwise;
        try { return f(phys[0].hPhysicalMonitor); }
        finally { DestroyPhysicalMonitors(count, phys); }
    }

    /// <summary>A setting's current value, or null if the monitor didn't answer.</summary>
    public static int? Get(MonitorInfo m, byte code) =>
        WithPhysical<int?>(m, h => GetVCPFeatureAndVCPFeatureReply(h, code, IntPtr.Zero, out uint cur, out _) ? (int)cur : null, null);

    public static bool Set(MonitorInfo m, byte code, int value) => SetDetailed(m, code, value) == null;

    /// <summary>Sets a value; null on success, otherwise why not (for the log).</summary>
    public static string? SetDetailed(MonitorInfo m, byte code, int value)
    {
        string? why = null;
        // Monitors sometimes miss a command; try a few times.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            bool sent = WithPhysical(m, h =>
            {
                if (SetVCPFeature(h, code, (uint)value)) return true;
                why = $"the monitor refused or didn't answer (Windows error {Marshal.GetLastWin32Error()})";
                return false;
            }, false);
            if (sent) return null;
            why ??= "Windows has no DDC/CI connection to this monitor";
            Thread.Sleep(150);
        }
        return why;
    }

    /// <summary>What the monitor says it supports (its "capabilities string"), or null. Cached; takes about a second.</summary>
    public static string? Capabilities(MonitorInfo m)
    {
        if (CapsCache.TryGetValue(m.Name, out var cached)) return cached;
        var caps = WithPhysical<string?>(m, h =>
        {
            if (!GetCapabilitiesStringLength(h, out uint len) || len == 0) return null;
            var buf = new byte[len];
            return CapabilitiesRequestAndCapabilitiesReply(h, buf, len) ? Encoding.ASCII.GetString(buf).TrimEnd('\0') : null;
        }, null);
        if (caps != null) CapsCache[m.Name] = caps;
        return caps;
    }

    /// <summary>The input sources the monitor lists (code 60 in its capabilities), or the usual ones if it doesn't say.</summary>
    public static List<int> Inputs(string? caps)
    {
        if (caps != null)
        {
            var match = Regex.Match(caps, @"(?<![0-9A-Fa-f])60\s*\(([0-9A-Fa-f\s]+)\)");
            if (match.Success)
            {
                var found = match.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(t => Convert.ToInt32(t, 16)).Distinct().ToList();
                if (found.Count > 0) return found;
            }
        }
        return [0x0F, 0x10, 0x11, 0x12];
    }

    /// <summary>The standard (MCCS) names for input source codes.</summary>
    public static string InputName(int code) => code switch
    {
        0x01 => "VGA 1",
        0x02 => "VGA 2",
        0x03 => "DVI 1",
        0x04 => "DVI 2",
        0x0F => "DisplayPort 1",
        0x10 => "DisplayPort 2",
        0x11 => "HDMI 1",
        0x12 => "HDMI 2",
        0x1B => "USB-C",
        _ => $"Input {code:X2}",
    };

    // ---- Samsung's own input numbers ---------------------------------------------------
    // Some Samsung monitors list the standard input codes (HDMI 1 = 11, HDMI 2 = 12,
    // DisplayPort = 0F) but only act on their own, and report those back too:
    // HDMI 1 = 05, HDMI 2 = 06, and on the LS32H71x DisplayPort = 07 (it reports 07 while
    // showing DisplayPort and ignores 0F). The U32H750 (ddcutil's notes) uses 05 and 06.
    // These monitors also only listen on the cable of the input they're showing.

    /// <summary>Samsung model names look like LS32H71x, U32H75x, S27R65x.</summary>
    public static bool UsesSamsungNumbers(string monitorName) =>
        Regex.IsMatch(monitorName, @"^L?[SU]\d{2}[A-Z]\d", RegexOptions.IgnoreCase);

    /// <summary>The number to send to this monitor for a standard input code.</summary>
    public static int ToWire(string monitorName, int code) =>
        !UsesSamsungNumbers(monitorName) ? code : code switch { 0x11 => 0x05, 0x12 => 0x06, 0x0F => 0x07, _ => code };

    /// <summary>The standard input code for a number this monitor reported.</summary>
    public static int FromWire(string monitorName, int value) =>
        !UsesSamsungNumbers(monitorName) ? value : (value & 0xFF) switch { 0x05 => 0x11, 0x06 => 0x12, 0x07 => 0x0F, var v => v };

    /// <summary>What happened when switching an input, for the log and for a note.</summary>
    public sealed record SwitchOutcome(bool Sent, int? Before, int? After, string? Problem);

    /// <summary>
    /// Switches a monitor's input. Always sends the command: some monitors (Samsung among
    /// them) report the wrong current input, so "already there" can't be trusted. Then
    /// reads the input back, to tell "switched" from "took the command but ignored it".
    /// </summary>
    /// <remarks>Before and After are standard codes (translated back for Samsung).</remarks>
    public static SwitchOutcome SetInputDetailed(MonitorInfo m, int input)
    {
        var raw = SendInputRaw(m, ToWire(m.Name, input));
        return raw with
        {
            Before = raw.Before is int b ? FromWire(m.Name, b) : null,
            After = raw.After is int a ? FromWire(m.Name, a) : null,
        };
    }

    /// <summary>Sends an input number exactly as given (for testing which numbers a monitor uses).</summary>
    public static SwitchOutcome SendInputRaw(MonitorInfo m, int value)
    {
        int? before = Get(m, InputSource);
        string? problem = SetDetailed(m, InputSource, value);
        if (problem != null) return new SwitchOutcome(false, before, null, problem);
        Thread.Sleep(1500); // switching takes a moment; the monitor may not answer meanwhile
        int? after = Get(m, InputSource);
        return new SwitchOutcome(true, before, after, null);
    }

    public static bool SetInput(MonitorInfo m, int input) => SetInputDetailed(m, input).Sent;

    // ---- Windows API -----------------------------------------------------------
    // Struct fields filled in by Windows, some of which this code never reads.
#pragma warning disable CS0649, CS0169

    private const uint QDC_ONLY_ACTIVE_PATHS = 2;

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Native.RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public Native.RECT rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szPhysicalMonitorDescription;
    }

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint count);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count, [Out] PHYSICAL_MONITOR[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint count, PHYSICAL_MONITOR[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, IntPtr type, out uint current, out uint maximum);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetCapabilitiesStringLength(IntPtr monitor, out uint length);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool CapabilitiesRequestAndCapabilitiesReply(IntPtr monitor, [Out] byte[] caps, uint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathSource { public LUID adapterId; public uint id, modeInfoIdx, statusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathTarget
    {
        public LUID adapterId;
        public uint id, modeInfoIdx, outputTechnology, rotation, scaling, refreshNumerator, refreshDenominator, scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo { public PathSource source; public PathTarget target; public uint flags; } // 72 bytes

    [StructLayout(LayoutKind.Sequential)]
    private struct ModeInfo // 64 bytes; only the size matters here
    {
        public uint infoType, id;
        public LUID adapterId;
        public ulong u0, u1, u2, u3, u4, u5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoHeader { public uint type, size; public LUID adapterId; public uint id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceDeviceName
    {
        public DeviceInfoHeader header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
    }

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
    private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName request);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName request);
#pragma warning restore CS0649, CS0169
}
