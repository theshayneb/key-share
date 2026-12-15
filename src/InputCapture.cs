using System.Runtime.InteropServices;
using static KeyShare.Native;

namespace KeyShare;

/// <summary>
/// Global keyboard and mouse hooks on the host. While control is on the other
/// PC, local input is swallowed and forwarded instead.
///
/// Windows waits for a low-level hook before every single mouse move and key,
/// on every app. So the hooks live on their own high-priority thread that does
/// nothing else: if anything in KeyShare is slow (the window, the clipboard, a
/// disk), the mouse doesn't notice. Callbacks only update a few arrays and queue
/// a message. Public methods may be called from any thread; they are run on the
/// hook thread.
/// </summary>
internal sealed class InputCapture : IDisposable
{
    private const byte None = 0, Local = 1, Remote = 2, Swallow = 3;
    private const int VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_LMENU = 0xA4, VK_RMENU = 0xA5,
        VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

    private readonly HostService _host;
    private readonly Action<byte[]> _send;
    private readonly HookProc _keyProc, _mouseProc; // held in fields so the GC never collects them
    private IntPtr _keyHook, _mouseHook;

    private volatile bool _remote;
    private POINT _park;

    private readonly Thread _thread;
    private Control? _invoker; // created on the hook thread, used to run work there
    private Exception? _startError;

    // Which side got the "down" of each key and button, so the matching "up"
    // goes to the same side even if control switched in between. That is what
    // keeps keys from getting stuck when you switch while holding Ctrl or drag.
    private readonly byte[] _keyOwner = new byte[256];
    private readonly bool[] _keyDown = new bool[256];
    private readonly byte[] _buttonOwner = new byte[5];

    private volatile SwitchKey _switchKey = SwitchKey.Default;
    public SwitchKey SwitchKey { get => _switchKey; set => _switchKey = value; }
    private volatile SwitchKey? _monitorKey;
    /// <summary>The key that switches the monitor's input (null = none). Swallowed like the switch key.</summary>
    public SwitchKey? MonitorKey { get => _monitorKey; set => _monitorKey = value; }
    /// <summary>The monitor key was pressed. Raised on the hook thread; keep it quick.</summary>
    public event Action? MonitorKeyPressed;
    /// <summary>Installing the hooks failed after a wake or unlock.</summary>
    public event Action<Exception>? HooksFailed;
    /// <summary>The cursor came back to this PC by the switch key (so it may be hard to spot).</summary>
    public event Action? ReturnedByKey;
    public bool IsRemote => _remote;
    public event Action<bool>? RemoteChanged;

    /// <param name="host">Knows the joined PCs, decides which one gets control, and sends to it.</param>
    public InputCapture(HostService host)
    {
        _host = host;
        _send = host.Send;
        _keyProc = KeyboardProc;
        _mouseProc = MouseProc;

        using var started = new ManualResetEventSlim();
        _thread = new Thread(() => HookThread(started)) { IsBackground = true, Name = "input hooks", Priority = ThreadPriority.Highest };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        started.Wait();
        if (_startError != null) throw _startError;
        StallMonitor.Watch("input hook thread", a => Post(a), () => _invoker == null);
    }

    private void HookThread(ManualResetEventSlim started)
    {
        try
        {
            _invoker = new Control();
            _invoker.CreateControl();
            Install();
        }
        catch (Exception ex)
        {
            _startError = ex;
            started.Set();
            return;
        }
        started.Set();
        Application.Run(); // the message loop the hooks are called through
        Uninstall();
        _invoker.Dispose();
        _invoker = null;
    }

    /// <summary>Runs <paramref name="action"/> on the hook thread.</summary>
    private void Post(Action action)
    {
        try { _invoker?.BeginInvoke(action); }
        catch (InvalidOperationException) { } // shutting down
    }

    private void Install()
    {
        IntPtr module = GetModuleHandle(null);
        _keyHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, module, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
        if (_keyHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            Uninstall();
            throw new InvalidOperationException($"Could not install input hooks (error {err}).");
        }
    }

    /// <summary>
    /// Puts the hooks back. Windows silently drops a hook that is slow to answer,
    /// which can happen while the PC wakes up, so this runs after sleep and unlock.
    /// </summary>
    public void Reinstall() => Post(() =>
    {
        try
        {
            Uninstall();
            Install();
        }
        catch (Exception ex)
        {
            Log.Error("Reinstalling hooks", ex);
            HooksFailed?.Invoke(ex);
        }
    });

    // ---- Switching ------------------------------------------------------

    /// <summary>Control is now on another PC (the host service already told it): park the local cursor.</summary>
    // ---- Screens showing another PC ------------------------------------------------
    //
    // A monitor switched to another PC's input (the Samsung showing the laptop) is still part
    // of this PC's desktop in Windows, but you can't see it. The pointer should treat it as
    // gone: the edge is where the screens you can see end, coming back lands on one you can
    // see, and the parked pointer waits on the hidden one, where it's out of the way.

    private static volatile string[] _awayDevices = [];
    private static Rectangle[] _visible = [];
    private static Rectangle _visibleBounds, _awayBounds;
    private static long _screensAt = long.MinValue / 2;

    /// <summary>The screen (device name, like \\.\DISPLAY1) now showing another PC, or null for none.</summary>
    public static void SetAway(string? device)
    {
        string? was = _awayDevices.Length > 0 ? _awayDevices[0] : null;
        if (string.Equals(was, device, StringComparison.OrdinalIgnoreCase)) return;
        _awayDevices = device == null ? [] : [device];
        Volatile.Write(ref _screensAt, long.MinValue / 2); // look again
        Log.Info(device == null ? "No monitor is showing another PC" : $"{device} is showing another PC: the mouse goes around it");
    }

    /// <summary>The screens you can see (all but those showing another PC), refreshed every couple of seconds.</summary>
    private static Rectangle[] VisibleScreens(out Rectangle bounds)
    {
        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _screensAt) > 2000)
        {
            var away = _awayDevices;
            var all = Screen.AllScreens;
            bool IsAway(Screen s) => Array.Exists(away, d => string.Equals(d, s.DeviceName, StringComparison.OrdinalIgnoreCase));
            var visible = all.Where(s => !IsAway(s)).Select(s => s.Bounds).ToArray();
            var hidden = all.Where(IsAway).Select(s => s.Bounds).FirstOrDefault();
            if (visible.Length == 0) visible = all.Select(s => s.Bounds).ToArray();
            _visible = visible;
            _visibleBounds = visible.Length == 0 ? VirtualScreen() : visible.Aggregate(Rectangle.Union);
            _awayBounds = hidden;
            Volatile.Write(ref _screensAt, now);
        }
        bounds = _visibleBounds;
        return _visible;
    }

    private void GoRemote(string how)
    {
        Log.Info($"Control to {_host.ActiveName} ({how})");
        _remote = true;
        VisibleScreens(out _);
        // Park the pointer out of sight on a screen showing another PC; otherwise on the
        // screen it left from (not always the main one, where its jiggling looked like the switch).
        var screen = !_awayBounds.IsEmpty ? _awayBounds
            : GetCursorPos(out var here) ? Screen.FromPoint(new Point(here.X, here.Y)).Bounds
            : Screen.PrimaryScreen?.Bounds ?? VirtualScreen();
        _park = new POINT(screen.Left + screen.Width / 2, screen.Top + screen.Height / 2);
        ClipCursor(IntPtr.Zero); // a game here may have fenced the cursor in
        SetCursorPos(_park.X, _park.Y);
        RemoteChanged?.Invoke(true);
    }

    /// <summary>
    /// Gives control back to this PC. <paramref name="along"/> &lt; 0 puts the cursor in the
    /// middle; otherwise it appears on the edge of <paramref name="side"/>, where it came back.
    /// </summary>
    public void ReturnToLocal(float along, bool tellOther, Side side = Side.Left) => Post(() => ReturnToLocalCore(along, tellOther, side));

    private void ReturnToLocalCore(float along, bool tellOther, Side side = Side.Left)
    {
        if (!_remote) return;
        _remote = false;
        Log.Info(along < 0 ? "Control back to this PC (switch key)" : "Control back to this PC (edge)");
        _host.LeaveActive(tellOther);

        var vs = VirtualScreen();
        int x, y;
        if (along < 0)
        {
            var screen = Screen.PrimaryScreen?.Bounds ?? vs;
            x = screen.Left + screen.Width / 2;
            y = screen.Top + screen.Height / 2;
        }
        else
        {
            var screens = VisibleScreens(out var seen);
            (x, y) = PointOnEdge(side, Math.Clamp(along, 0f, 1f), seen, screens);
        }
        SetCursorPos(x, y);

        // Keys held on the other PC keep sending their "up" there (see _keyOwner).
        RemoteChanged?.Invoke(false);
        if (along < 0) ReturnedByKey?.Invoke();
    }

    /// <summary>
    /// Where the pointer comes back in across <paramref name="side"/>: on a monitor that really
    /// is at that edge, at the matching spot along it. (A spot taken along the whole desktop
    /// can fall in a gap between monitors of different heights, and Windows then moves the
    /// pointer to whichever monitor is nearest, which may be the wrong one.)
    /// </summary>
    private static (int x, int y) PointOnEdge(Side side, float along, Rectangle vs, Rectangle[] screens)
    {
        bool vertical = side is Side.Left or Side.Right;
        // The monitors that touch this edge of the desktop.
        var edge = side switch
        {
            Side.Left => screens.Where(b => b.Left == screens.Min(o => o.Left)),
            Side.Right => screens.Where(b => b.Right == screens.Max(o => o.Right)),
            Side.Top => screens.Where(b => b.Top == screens.Min(o => o.Top)),
            _ => screens.Where(b => b.Bottom == screens.Max(o => o.Bottom)),
        };
        // Of those, the one covering that spot along the whole edge, or else the nearest.
        int spot = vertical ? vs.Top + (int)(along * vs.Height) : vs.Left + (int)(along * vs.Width);
        var target = edge.OrderBy(b => vertical
            ? (spot < b.Top ? b.Top - spot : spot >= b.Bottom ? spot - b.Bottom + 1 : 0)
            : (spot < b.Left ? b.Left - spot : spot >= b.Right ? spot - b.Right + 1 : 0)).FirstOrDefault();
        if (target.IsEmpty) target = vs;
        int ay = target.Top + (int)(along * (target.Height - 1));
        int ax = target.Left + (int)(along * (target.Width - 1));
        return side switch
        {
            Side.Left => (target.Left + 3, ay),
            Side.Right => (target.Right - 4, ay),
            Side.Top => (ax, target.Top + 3),
            _ => (ax, target.Bottom - 4),
        };
    }

    /// <summary>The active PC's link dropped: take control back without talking to it.</summary>
    public void ForceLocal() => Post(() =>
    {
        if (_remote) ReturnToLocalCore(-1, tellOther: false);
        for (int i = 0; i < _keyOwner.Length; i++) if (_keyOwner[i] == Remote) _keyOwner[i] = None;
        for (int i = 0; i < _buttonOwner.Length; i++) if (_buttonOwner[i] == Remote) _buttonOwner[i] = None;
    });

    public void Toggle() => Post(ToggleCore);

    /// <summary>The switch key: this PC, then each joined PC in turn, then back to this PC.</summary>
    private void ToggleCore()
    {
        if (_host.CycleNext())
        {
            if (!_remote) GoRemote("switch key");
            else Log.Info($"Control to {_host.ActiveName} (switch key)");
        }
        else if (_remote) ReturnToLocalCore(-1, tellOther: false); // CycleNext already told the last PC
        else Log.Info("Switch key pressed, but no other PC is connected");
    }

    /// <summary>Is the pointer pushing against an edge that has a joined PC beyond it?</summary>
    private bool HitsEdge(POINT p, out Side side, out float along)
    {
        VisibleScreens(out var vs); // the edge is where the screens you can see end
        // Cheap tests first: this runs on every mouse move.
        if (p.X <= vs.Left) { side = Side.Left; along = (p.Y - vs.Top) / (float)vs.Height; }
        else if (p.X >= vs.Right - 1) { side = Side.Right; along = (p.Y - vs.Top) / (float)vs.Height; }
        else if (p.Y <= vs.Top) { side = Side.Top; along = (p.X - vs.Left) / (float)vs.Width; }
        else if (p.Y >= vs.Bottom - 1) { side = Side.Bottom; along = (p.X - vs.Left) / (float)vs.Width; }
        else { side = default; along = 0; return false; }
        return _host.HasPeerOn(side);
    }

    private bool AnyButtonDown()
    {
        foreach (var o in _buttonOwner) if (o != None) return true;
        return false;
    }

    // ---- Hooks ----------------------------------------------------------

    private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        try
        {
            var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if ((m.flags & LLMHF_INJECTED) == 0 && HandleMouse((int)wParam, m))
                return 1; // swallowed
        }
        catch (Exception ex)
        {
            Log.Error("Mouse hook", ex);
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    /// <returns>true to swallow the event locally.</returns>
    private bool HandleMouse(int msg, MSLLHOOKSTRUCT m)
    {
        switch (msg)
        {
            case WM_MOUSEMOVE:
                if (!_remote)
                {
                    // No switching mid-drag, so snapping a window to the edge still works.
                    if (!AnyButtonDown() && HitsEdge(m.pt, out var side, out float along) && _host.EnterFromHome(side, along))
                    {
                        GoRemote("edge");
                        return true;
                    }
                    return false;
                }
                // Measure from where the cursor really is, not from where we parked it:
                // a game on this PC may keep moving it back to the middle of its window.
                if (!GetCursorPos(out var cur)) cur = _park;
                int dx = m.pt.X - cur.X, dy = m.pt.Y - cur.Y;
                if (dx != 0 || dy != 0) { _send(Protocol.Move(dx, dy)); Power.NoteForwardedInput(); }
                KeepParked(cur);
                return true; // the local cursor stays put

            case WM_LBUTTONDOWN: return Button(0, true);
            case WM_LBUTTONUP: return Button(0, false);
            case WM_RBUTTONDOWN: return Button(1, true);
            case WM_RBUTTONUP: return Button(1, false);
            case WM_MBUTTONDOWN: return Button(2, true);
            case WM_MBUTTONUP: return Button(2, false);
            case WM_XBUTTONDOWN: return Button((m.mouseData >> 16) == 2 ? 4 : 3, true);
            case WM_XBUTTONUP: return Button((m.mouseData >> 16) == 2 ? 4 : 3, false);

            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
                if (!_remote) return false;
                _send(Protocol.Wheel((short)(m.mouseData >> 16), msg == WM_MOUSEHWHEEL));
                return true;
        }
        return false;
    }

    /// <summary>
    /// Keeps the cursor away from the screen edges and out of a game's mouse
    /// fence while the other PC has control. Otherwise movement towards an edge
    /// or fence would get cut off.
    /// </summary>
    private void KeepParked(POINT cur)
    {
        if (GetClipCursor(out var clip))
        {
            var vs = VirtualScreen();
            if (clip.Left > vs.Left || clip.Top > vs.Top || clip.Right < vs.Right || clip.Bottom < vs.Bottom)
                ClipCursor(IntPtr.Zero);
        }
        if (Math.Abs(cur.X - _park.X) > 100 || Math.Abs(cur.Y - _park.Y) > 100)
            SetCursorPos(_park.X, _park.Y);
    }

    private bool Button(int index, bool down)
    {
        if (down && _monitorKey is { IsMouse: true } mk && index == mk.Button && _buttonOwner[index] == None && ModsMatch(mk))
        {
            _buttonOwner[index] = Swallow;
            MonitorKeyPressed?.Invoke();
            return true;
        }
        if (down && SwitchKey.IsMouse && index == SwitchKey.Button && _buttonOwner[index] == None && ModsMatch(SwitchKey))
        {
            _buttonOwner[index] = Swallow; // and its release goes nowhere too
            Log.Info($"Switch key ({SwitchKey}) pressed");
            ToggleCore();
            return true;
        }
        if (_buttonOwner[index] == Swallow)
        {
            if (!down) _buttonOwner[index] = None;
            return true;
        }

        byte owner = _buttonOwner[index];
        if (owner == None) owner = _remote ? Remote : Local;
        _buttonOwner[index] = down ? owner : None;
        if (owner != Remote) return false;
        _send(Protocol.Button(index, down));
        return true;
    }

    private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return CallNextHookEx(_keyHook, nCode, wParam, lParam);
        try
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if ((k.flags & LLKHF_INJECTED) == 0 && HandleKey(k))
                return 1;
        }
        catch (Exception ex)
        {
            Log.Error("Keyboard hook", ex);
        }
        return CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    private bool HandleKey(KBDLLHOOKSTRUCT k)
    {
        int vk = (int)(k.vkCode & 0xFF);
        bool up = (k.flags & LLKHF_UP) != 0;

        if (!up && _monitorKey is { IsMouse: false } mkey && vk == mkey.Vk && _keyOwner[vk] == None && ModsMatch(mkey))
        {
            _keyOwner[vk] = Swallow;
            _keyDown[vk] = true;
            MonitorKeyPressed?.Invoke();
            return true;
        }
        if (!up && !SwitchKey.IsMouse && vk == SwitchKey.Vk && _keyOwner[vk] == None && ModsMatch(SwitchKey))
        {
            // The switch key. The key itself goes nowhere, and neither does its release.
            _keyOwner[vk] = Swallow;
            _keyDown[vk] = true;
            Log.Info($"Switch key ({SwitchKey}) pressed");
            ToggleCore();
            return true;
        }

        byte owner = _keyOwner[vk];
        if (owner == None) owner = _remote ? Remote : Local;
        _keyOwner[vk] = up ? None : owner;
        _keyDown[vk] = !up;

        if (owner == Swallow) return true;
        if (owner != Remote) return false;
        _send(Protocol.Key(vk, (int)k.scanCode, up, (k.flags & LLKHF_EXTENDED) != 0));
        Power.NoteForwardedInput();
        return true;
    }

    /// <summary>Exactly the switch key's modifiers are held (no more, no fewer).</summary>
    private bool ModsMatch(SwitchKey key)
    {
        int held = (_keyDown[VK_LCONTROL] || _keyDown[VK_RCONTROL] ? SwitchKey.Ctrl : 0) |
                   (_keyDown[VK_LMENU] || _keyDown[VK_RMENU] ? SwitchKey.Alt : 0) |
                   (_keyDown[VK_LSHIFT] || _keyDown[VK_RSHIFT] ? SwitchKey.Shift : 0) |
                   (_keyDown[VK_LWIN] || _keyDown[VK_RWIN] ? SwitchKey.Win : 0);
        return held == key.Mods;
    }

    private void Uninstall()
    {
        if (_keyHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyHook); _keyHook = IntPtr.Zero; }
        if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
    }

    public void Dispose()
    {
        if (!_thread.IsAlive) return;
        Post(Application.ExitThread); // ends the loop; the thread then unhooks
        if (Thread.CurrentThread != _thread) _thread.Join(2000);
    }
}
