using System.Runtime.InteropServices;
using System.Text;

namespace KeyShare;

/// <summary>
/// Moves the windows on one display to another and back again, keeping their size and
/// state (maximized stays maximized). Used while a monitor shows another PC, so this
/// PC's windows, and their taskbar buttons, are on a screen you can see.
/// </summary>
internal static class WindowMover
{
    private static readonly List<(IntPtr Window, WINDOWPLACEMENT Placement)> Moved = [];

    /// <summary>Moves every ordinary window whose middle is on <paramref name="from"/> to <paramref name="to"/>. Returns how many.</summary>
    public static int MoveAll(Rectangle from, Rectangle to)
    {
        Moved.Clear();
        var windows = new List<IntPtr>();
        EnumWindows((h, _) => { if (Ordinary(h)) windows.Add(h); return true; }, IntPtr.Zero);
        int dx = to.Left - from.Left, dy = to.Top - from.Top;
        foreach (var w in windows)
        {
            if (!GetWindowRect(w, out var r)) continue;
            var middle = new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
            if (!from.Contains(middle)) continue;
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (!GetWindowPlacement(w, ref wp)) continue;
            var moved = wp;
            int width = Math.Min(wp.normal.Right - wp.normal.Left, to.Width);
            int height = Math.Min(wp.normal.Bottom - wp.normal.Top, to.Height);
            int left = Math.Clamp(wp.normal.Left + dx, to.Left, to.Right - width);
            int top = Math.Clamp(wp.normal.Top + dy, to.Top, to.Bottom - height);
            moved.normal = new RECT { Left = left, Top = top, Right = left + width, Bottom = top + height };
            moved.flags = 0;
            if (SetWindowPlacement(w, ref moved)) Moved.Add((w, wp)); // windows of admin apps refuse; they stay put
        }
        Log.Info($"Moved {Moved.Count} windows to the other display");
        return Moved.Count;
    }

    /// <summary>Puts every moved window back where it was (closed ones are skipped).</summary>
    public static void RestoreAll()
    {
        int n = 0;
        foreach (var (w, wp) in Moved)
        {
            var place = wp;
            if (IsWindow(w) && SetWindowPlacement(w, ref place)) n++;
        }
        if (Moved.Count > 0) Log.Info($"Moved {n} windows back");
        Moved.Clear();
    }

    /// <summary>A normal app window: visible, titled, not a tool window, popup child, hidden app or the taskbar.</summary>
    private static bool Ordinary(IntPtr h)
    {
        if (!IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero || GetWindowTextLength(h) == 0) return false;
        if ((GetWindowLongPtr(h, -20 /* GWL_EXSTYLE */).ToInt64() & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return false;
        if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return false;
        var cls = new StringBuilder(64);
        GetClassName(h, cls, cls.Capacity);
        return cls.ToString() is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW");
    }

#pragma warning disable CS0649, CS0169
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length, flags, showCmd;
        public POINT minPosition, maxPosition;
        public RECT normal;
    }
#pragma warning restore CS0649, CS0169

    private delegate bool EnumProc(IntPtr hwnd, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
}
