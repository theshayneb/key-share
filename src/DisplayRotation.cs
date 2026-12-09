using System.Runtime.InteropServices;

namespace KeyShare;

/// <summary>A screen's orientation, as Windows numbers it (clockwise steps of 90 degrees counted the other way).</summary>
internal enum Orientation
{
    Landscape = 0,        // DMDO_DEFAULT
    Portrait = 1,         // DMDO_90
    LandscapeFlipped = 2, // DMDO_180
    PortraitFlipped = 3,  // DMDO_270
}

/// <summary>
/// Rotates screens, like the Display settings page does (and iRotate): changes a
/// monitor's orientation, swapping its width and height when it turns between
/// landscape and portrait.
/// </summary>
internal static class DisplayRotation
{
    public static string Name(Orientation o) => o switch
    {
        Orientation.Landscape => "Landscape",
        Orientation.Portrait => "Portrait",
        Orientation.LandscapeFlipped => "Landscape (flipped)",
        _ => "Portrait (flipped)",
    };

    /// <summary>A monitor's current orientation, or null if Windows won't say.</summary>
    public static Orientation? Get(string device)
    {
        var dm = NewDevMode();
        return EnumDisplaySettingsEx(device, ENUM_CURRENT_SETTINGS, ref dm, 0) ? (Orientation)dm.dmDisplayOrientation : null;
    }

    /// <summary>Turns a monitor to <paramref name="to"/>. Returns null on success, or why not.</summary>
    public static string? Set(string device, Orientation to)
    {
        var dm = NewDevMode();
        if (!EnumDisplaySettingsEx(device, ENUM_CURRENT_SETTINGS, ref dm, 0)) return "Windows didn't report that screen's settings.";
        var from = (Orientation)dm.dmDisplayOrientation;
        if (from == to) return null;
        bool fromTall = from is Orientation.Portrait or Orientation.PortraitFlipped;
        bool toTall = to is Orientation.Portrait or Orientation.PortraitFlipped;
        if (fromTall != toTall) (dm.dmPelsWidth, dm.dmPelsHeight) = (dm.dmPelsHeight, dm.dmPelsWidth);
        dm.dmDisplayOrientation = (int)to;
        dm.dmFields = DM_DISPLAYORIENTATION | DM_PELSWIDTH | DM_PELSHEIGHT;
        int result = ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        Log.Info($"Rotate {device} from {Name(from)} to {Name(to)}: {(result == 0 ? "done" : $"refused ({result})")}");
        return result switch
        {
            0 => null,                                   // DISP_CHANGE_SUCCESSFUL
            1 => "Windows needs a restart to apply it.",  // DISP_CHANGE_RESTART
            -2 => "The graphics driver doesn't support rotating this screen.", // DISP_CHANGE_BADMODE
            _ => $"Windows refused (code {result}).",
        };
    }

    /// <summary>The Windows device name (\\.\DISPLAY1) of the screen the mouse is on.</summary>
    public static string? DeviceUnderMouse()
    {
        if (!Native.GetCursorPos(out var p)) return null;
        IntPtr h = MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        return GetMonitorInfo(h, ref mi) ? mi.szDevice : null;
    }

    private static DEVMODE NewDevMode() => new() { dmSize = (short)Marshal.SizeOf<DEVMODE>() };

    // ---- Windows API -----------------------------------------------------------
#pragma warning disable CS0649, CS0169
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int DM_DISPLAYORIENTATION = 0x80, DM_PELSWIDTH = 0x80000, DM_PELSHEIGHT = 0x100000;
    private const uint CDS_UPDATEREGISTRY = 0x01;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public Native.RECT rcMonitor, rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string deviceName, int modeNum, ref DEVMODE devMode, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string deviceName, ref DEVMODE devMode, IntPtr hwnd, uint flags, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Native.POINT pt, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);
#pragma warning restore CS0649, CS0169
}
