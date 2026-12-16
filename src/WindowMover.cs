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
    /// <summary>
    /// A window KeyShare moved. Positions are kept relative to the monitor (not as desktop
    /// coordinates), because making another display main shifts every coordinate.
    /// </summary>
    private sealed record Entry(long Window, uint Pid, int ShowCmd, int Flags, int L, int T, int W, int H, int PlacedL, int PlacedT);

    private sealed class State
    {
        public string From { get; set; } = "";  // device name of the monitor showing another PC ("" = none)
        public string To { get; set; } = "";    // device name of the display the windows went to
        public List<Entry> Moved { get; set; } = [];
    }

    private static readonly object Gate = new();
    private static State _state = Load();
    private static readonly string FilePath = Path.Combine(Log.Dir, "moved-windows.json");
    private static int _generation;
    private static readonly SemaphoreSlim Wake = new(0);
    private static int _watching;

    /// <summary>
    /// Moves every ordinary window on <paramref name="fromDevice"/> to <paramref name="toDevice"/>,
    /// and keeps doing so for windows that open there afterwards, until <see cref="RestoreAllAsync"/>.
    /// </summary>
    public static int MoveAll(string fromDevice, string toDevice)
    {
        lock (Gate)
        {
            // Already away (pressed again): keep the windows already moved, add any new ones.
            if (!string.Equals(_state.From, fromDevice, StringComparison.OrdinalIgnoreCase)) _state = new State();
            _state.From = fromDevice;
            _state.To = toDevice;
            Interlocked.Increment(ref _generation);
        }
        int n = Sweep();
        Log.Info($"Moved {n} windows to the other display; new windows that open on the hidden monitor will be moved too");
        StartWatching();
        return n;
    }

    /// <summary>Moves windows that are on the hidden monitor now (opened, or reappeared there). Returns how many.</summary>
    private static int Sweep()
    {
        string from, to;
        lock (Gate) { from = _state.From; to = _state.To; }
        if (from.Length == 0) return 0;
        var fromB = BoundsOf(from);
        var toB = BoundsOf(to);
        if (fromB.IsEmpty || toB.IsEmpty) return 0;

        var windows = new List<IntPtr>();
        EnumWindows((h, _) => { if (Ordinary(h)) windows.Add(h); return true; }, IntPtr.Zero);
        int n = 0;
        foreach (var w in windows)
        {
            if (!GetWindowRect(w, out var r)) continue;
            var middle = new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
            if (!fromB.Contains(middle)) continue;
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (!GetWindowPlacement(w, ref wp)) continue;
            int width = Math.Min(wp.normal.Right - wp.normal.Left, toB.Width);
            int height = Math.Min(wp.normal.Bottom - wp.normal.Top, toB.Height);
            int left = Math.Clamp(wp.normal.Left - fromB.Left + toB.Left, toB.Left, toB.Right - width);
            int top = Math.Clamp(wp.normal.Top - fromB.Top + toB.Top, toB.Top, toB.Bottom - height);
            var moved = wp;
            moved.normal = new RECT { Left = left, Top = top, Right = left + width, Bottom = top + height };
            moved.flags = 0;
            if (!SetWindowPlacement(w, ref moved)) continue; // windows of admin apps refuse; they stay put
            GetWindowThreadProcessId(w, out uint pid);
            lock (Gate)
            {
                int i = _state.Moved.FindIndex(e => e.Window == (long)w);
                var entry = new Entry((long)w, pid, wp.showCmd, wp.flags,
                    wp.normal.Left - fromB.Left, wp.normal.Top - fromB.Top,
                    wp.normal.Right - wp.normal.Left, wp.normal.Bottom - wp.normal.Top,
                    left - toB.Left, top - toB.Top);
                // Moved before and back on the hidden monitor (the app put it there): keep where it first was.
                if (i >= 0) _state.Moved[i] = _state.Moved[i] with { PlacedL = entry.PlacedL, PlacedT = entry.PlacedT };
                else _state.Moved.Add(entry);
            }
            n++;
        }
        if (n > 0) Save();
        return n;
    }

    /// <summary>Watches for windows opening on the hidden monitor: on every window shown, and every 2 seconds.</summary>
    private static void StartWatching()
    {
        if (Interlocked.Exchange(ref _watching, 1) != 0) return;
        new Thread(() =>
        {
            while (true)
            {
                Wake.Wait(2000);
                Thread.Sleep(300); // let a new window finish placing itself
                while (Wake.CurrentCount > 0) Wake.Wait(0);
                try
                {
                    bool away;
                    lock (Gate) away = _state.From.Length > 0;
                    if (!away) continue;
                    int n = Sweep();
                    if (n > 0) Log.Info($"Moved {n} window{(n == 1 ? "" : "s")} that opened on the hidden monitor");
                }
                catch (Exception ex) { Log.Error("Moving new windows", ex); }
            }
        }) { IsBackground = true, Name = "window mover" }.Start();
    }

    private static WinEventProc? _showProc;

    /// <summary>Call once on the window thread (it needs a message loop): notices windows as they appear.</summary>
    public static void InstallShowHook()
    {
        _showProc = (_, _, hwnd, idObject, idChild, _, _) =>
        {
            if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
            if (Volatile.Read(ref _watching) == 0) return;
            Wake.Release();
        };
        const uint EVENT_OBJECT_SHOW = 0x8002, WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
        SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, _showProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        // KeyShare restarted while a monitor was away: carry on watching it.
        lock (Gate) if (_state.From.Length > 0) { Log.Info($"Still moving windows off {_state.From} (from before KeyShare restarted)"); }
        if (_state.From.Length > 0) StartWatching();
    }

    /// <summary>
    /// Puts the moved windows back on the monitor they came from. Windows rearranges windows by
    /// itself just after the main display changes, so this waits for that first, then checks
    /// again a few seconds later. Windows you moved yourself meanwhile stay where you put them.
    /// </summary>
    public static async Task RestoreAllAsync()
    {
        State s;
        int gen;
        lock (Gate)
        {
            s = _state;
            _state = new State(); // stop moving new windows
            gen = Interlocked.Increment(ref _generation);
        }
        Save();
        if (s.Moved.Count == 0) return;

        await Task.Delay(1500);
        var put = await Task.Run(() => PutBack(s, firstPass: true));
        var back = new State { From = s.From, To = s.To, Moved = put };

        // Monitors with different scaling (125%, 150%…): arriving on the Samsung, many apps
        // grow themselves by the difference, on top of the size just given, so they come back
        // far too big. Now they're on the Samsung, setting the size again sticks.
        await Task.Delay(400);
        if (Volatile.Read(ref _generation) != gen) return;
        int resized = (await Task.Run(() => PutBack(back, firstPass: false))).Count;
        if (resized > 0) Log.Info($"Set {resized} windows back to their own size (the monitors' scaling differs)");

        await Task.Delay(3000);
        if (Volatile.Read(ref _generation) != gen) return; // switched away again meanwhile
        int again = (await Task.Run(() => PutBack(back, firstPass: false))).Count;
        if (again > 0) Log.Info($"Put {again} windows back a second time (Windows had moved them)");
    }

    /// <summary>For the tray menu: put windows back now, without waiting.</summary>
    public static void RestoreAll() => _ = RestoreAllAsync();

    /// <summary>Returns the windows it put back (first pass) or put back again (second pass).</summary>
    private static List<Entry> PutBack(State s, bool firstPass)
    {
        var fromB = BoundsOf(s.From);
        var toB = BoundsOf(s.To);
        var done = new List<Entry>();
        int skippedUser = 0, gone = 0, refused = 0;
        if (fromB.IsEmpty) { Log.Info($"Couldn't put windows back: {s.From} isn't on in Windows"); return done; }
        foreach (var e in s.Moved)
        {
            var w = (IntPtr)e.Window;
            if (!IsWindow(w) || GetWindowThreadProcessId(w, out uint pid) == 0 || pid != e.Pid) { gone++; continue; }
            var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (!GetWindowPlacement(w, ref wp)) { gone++; continue; }
            int wantL = fromB.Left + e.L, wantT = fromB.Top + e.T;
            bool there = Math.Abs(wp.normal.Left - wantL) <= 8 && Math.Abs(wp.normal.Top - wantT) <= 8 &&
                         Math.Abs(wp.normal.Right - wp.normal.Left - e.W) <= 8 && Math.Abs(wp.normal.Bottom - wp.normal.Top - e.H) <= 8 &&
                         wp.showCmd == e.ShowCmd;
            if (firstPass)
            {
                // Still where KeyShare put it? If you moved it yourself (to another screen, or well
                // away from that spot), leave it. Small shifts are Windows making room for the taskbar.
                var mid = new Point((wp.normal.Left + wp.normal.Right) / 2, (wp.normal.Top + wp.normal.Bottom) / 2);
                if (!toB.IsEmpty && (!toB.Contains(mid) ||
                    Math.Abs(wp.normal.Left - (toB.Left + e.PlacedL)) > 150 || Math.Abs(wp.normal.Top - (toB.Top + e.PlacedT)) > 150))
                { skippedUser++; continue; }
            }
            else if (there) continue;
            var place = wp;
            place.showCmd = e.ShowCmd;
            place.flags = e.Flags;
            place.normal = new RECT { Left = wantL, Top = wantT, Right = wantL + e.W, Bottom = wantT + e.H };
            if (SetWindowPlacement(w, ref place)) done.Add(e); else refused++;
        }
        if (firstPass)
            Log.Info($"Moved {done.Count} of {s.Moved.Count} windows back" +
                     (skippedUser > 0 ? $"; {skippedUser} left where you moved them" : "") +
                     (gone > 0 ? $"; {gone} closed meanwhile" : "") +
                     (refused > 0 ? $"; {refused} refused (running as administrator?)" : ""));
        return done;
    }

    private static Rectangle BoundsOf(string device) =>
        Screen.AllScreens.FirstOrDefault(sc => string.Equals(sc.DeviceName, device, StringComparison.OrdinalIgnoreCase))?.Bounds ?? Rectangle.Empty;

    private static State Load()
    {
        try
        {
            string path = Path.Combine(Log.Dir, "moved-windows.json");
            if (File.Exists(path)) return System.Text.Json.JsonSerializer.Deserialize<State>(File.ReadAllText(path)) ?? new State();
        }
        catch (Exception ex) { Log.Error("Reading moved windows", ex); }
        return new State();
    }

    private static void Save()
    {
        try
        {
            string json;
            lock (Gate) json = System.Text.Json.JsonSerializer.Serialize(_state);
            Directory.CreateDirectory(Log.Dir);
            File.WriteAllText(FilePath, json);
        }
        catch (Exception ex) { Log.Error("Saving moved windows", ex); }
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
    private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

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
