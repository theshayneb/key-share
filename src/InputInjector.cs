using System.Buffers.Binary;
using static KeyShare.Native;

namespace KeyShare;

/// <summary>Plays the host's input on this PC with SendInput.</summary>
internal sealed class InputInjector
{
    private readonly object _gate = new();
    private bool _active;
    private POINT _lastPos;
    private Side _hostSide; // the host's setting: where THIS PC sits relative to the host
    private readonly Dictionary<int, (ushort vk, ushort scan, bool ext)> _keysDown = new();
    private readonly bool[] _buttonsDown = new bool[5];

    /// <summary>Called when the cursor runs off the edge that leads back to the host.</summary>
    public Action<float>? RequestReturn { get; set; }
    /// <summary>Called when the cursor runs off the far edge, towards a PC further along the row.</summary>
    public Action<float>? RequestOnward { get; set; }
    private long _lastOnward;
    public event Action<bool>? ActiveChanged;
    /// <summary>Control arrived by the switch key, so the cursor jumped to the middle of the screen.</summary>
    public event Action? ArrivedByKey;

    public void Handle(byte[] m)
    {
        lock (_gate)
        {
            switch ((Msg)m[0])
            {
                case Msg.Enter when m.Length >= 7:
                    Enter((EnterAt)m[1], (Side)m[2], BinaryPrimitives.ReadSingleLittleEndian(m.AsSpan(3)));
                    break;
                case Msg.Leave:
                    if (_active) Log.Info("Control moved on from this PC");
                    SetActive(false);
                    break;
                case Msg.Move when m.Length >= 5:
                    Move(BinaryPrimitives.ReadInt16LittleEndian(m.AsSpan(1)), BinaryPrimitives.ReadInt16LittleEndian(m.AsSpan(3)));
                    break;
                case Msg.Button when m.Length >= 3:
                    Button(m[1], m[2] == 1);
                    break;
                case Msg.Wheel when m.Length >= 4:
                    Wheel(BinaryPrimitives.ReadInt16LittleEndian(m.AsSpan(1)), m[3] == 1);
                    break;
                case Msg.Key when m.Length >= 6:
                    Key(BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(1)), BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(3)), m[5]);
                    break;
            }
        }
    }

    private void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        ActiveChanged?.Invoke(active);
    }

    private void Enter(EnterAt at, Side hostSide, float along)
    {
        bool center = at == EnterAt.Center;
        _hostSide = hostSide;
        var vs = VirtualScreen();
        int x, y;
        if (center)
        {
            var s = Screen.PrimaryScreen?.Bounds ?? vs;
            x = s.Left + s.Width / 2;
            y = s.Top + s.Height / 2;
        }
        else
        {
            along = Math.Clamp(along, 0f, 1f);
            int ax = vs.Left + (int)(along * (vs.Width - 1));
            int ay = vs.Top + (int)(along * (vs.Height - 1));
            // The host's right edge leads to our left edge, and so on. Coming back
            // from a PC further along the row, we enter from the other (far) edge.
            Side towardsHost = Opposite(hostSide);
            Side edge = at == EnterAt.FarEdge ? hostSide : towardsHost;
            (x, y) = edge switch
            {
                Side.Left => (vs.Left + 2, ay),
                Side.Right => (vs.Right - 3, ay),
                Side.Top => (ax, vs.Top + 2),
                _ => (ax, vs.Bottom - 3),
            };
        }
        InputSink.SetCursor(x, y);
        _lastPos = new POINT(x, y);
        // A real (if tiny) movement: Windows keeps the pointer hidden until it
        // sees one, for example after touch input or on a PC with no mouse.
        InputSink.Send(RelativeMove(1, 0));
        InputSink.Send(RelativeMove(-1, 0));
        Log.Info(center ? "Got control (switch key)" : "Got control (edge)");
        SetActive(true);
        if (center) ArrivedByKey?.Invoke();
    }

    private void Move(int dx, int dy)
    {
        if (!_active) return;

        // A game here is holding the mouse (pointer hidden or fenced in). Games
        // read raw movement, which placing the cursor doesn't produce, so send
        // real movement. The pointer can't reach an edge like this, so the
        // switch key is the way back.
        if (!InputSink.SessionLocked && MouseIsCaptured())
        {
            InputSink.Send(RelativeMove(dx, dy));
            return;
        }

        // While locked, this app can't read the cursor; use where it last put it.
        if (InputSink.SessionLocked || !GetCursorPos(out var p)) p = _lastPos;
        int nx = p.X + dx, ny = p.Y + dy;
        var vs = VirtualScreen();

        bool back = _hostSide switch
        {
            Side.Right => nx < vs.Left,
            Side.Left => nx > vs.Right - 1,
            Side.Bottom => ny < vs.Top,
            _ => ny > vs.Bottom - 1,
        };
        // The far edge leads on to the next PC in the row, if the host has one there.
        // Keep the pointer here and ask; the host answers with Leave if there is one.
        bool onward = _hostSide switch
        {
            Side.Left => nx < vs.Left,
            Side.Right => nx > vs.Right - 1,
            Side.Top => ny < vs.Top,
            _ => ny > vs.Bottom - 1,
        };
        if (onward && !AnyButtonDown() && Environment.TickCount64 - _lastOnward > 250)
        {
            _lastOnward = Environment.TickCount64;
            RequestOnward?.Invoke(_hostSide is Side.Left or Side.Right
                ? (p.Y - vs.Top) / (float)vs.Height
                : (p.X - vs.Left) / (float)vs.Width);
        }

        if (back && !AnyButtonDown())
        {
            float along = _hostSide is Side.Left or Side.Right
                ? (p.Y - vs.Top) / (float)vs.Height
                : (p.X - vs.Left) / (float)vs.Width;
            SetActive(false);
            RequestReturn?.Invoke(along);
            return;
        }

        nx = Math.Clamp(nx, vs.Left, vs.Right - 1);
        ny = Math.Clamp(ny, vs.Top, vs.Bottom - 1);
        MoveTo(nx, ny, vs);
        _lastPos = new POINT(nx, ny);
    }

    /// <summary>
    /// Moves the pointer to (x, y) with real mouse input, as a mouse would, not by just
    /// placing it. Apps then see ordinary movement, which matters for dragging: on some
    /// PCs, a pointer that is only placed while a button is held doesn't count as a drag,
    /// and press, move, release comes out as a plain click.
    /// </summary>
    private static void MoveTo(int x, int y, System.Drawing.Rectangle vs)
    {
        // Absolute positions are 0..65535 across all screens. Windows turns them back into
        // pixels by multiplying and dropping the fraction, so this form lands exactly on (x, y).
        int nx = (int)((long)(x - vs.Left) * 65536 / vs.Width) + 1;
        int ny = (int)((long)(y - vs.Top) * 65536 / vs.Height) + 1;
        InputSink.Send(new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = Math.Clamp(nx, 0, 65535), dy = Math.Clamp(ny, 0, 65535),
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                },
            },
        });
    }

    private static Side Opposite(Side s) => s switch
    {
        Side.Left => Side.Right,
        Side.Right => Side.Left,
        Side.Top => Side.Bottom,
        _ => Side.Top,
    };


    private static INPUT RelativeMove(int dx, int dy) =>
        new() { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = MOUSEEVENTF_MOVE } } };

    private bool AnyButtonDown() => _buttonsDown.Any(b => b);

    private void Button(int index, bool down)
    {
        if (index is < 0 or > 4) return;
        _buttonsDown[index] = down;
        uint flags = index switch
        {
            0 => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
            1 => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            2 => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP,
        };
        uint data = index switch { 3 => 1u, 4 => 2u, _ => 0u };
        InputSink.Send(Mouse(flags, data));
    }

    private static void Wheel(int delta, bool horizontal) =>
        InputSink.Send(Mouse(horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL, unchecked((uint)delta)));

    private void Key(ushort vk, ushort scan, byte flags)
    {
        bool up = (flags & 1) != 0, ext = (flags & 2) != 0;
        if (up) _keysDown.Remove(vk); else _keysDown[vk] = (vk, scan, ext);
        InputSink.Send(KeyInput(vk, scan, ext, up));
    }

    private static INPUT KeyInput(ushort vk, ushort scan, bool ext, bool up)
    {
        // Scan codes reproduce the physical key, so the other PC's own keyboard
        // layout applies. Media keys and Pause only work by virtual-key code.
        //
        // Modifiers (Shift, Ctrl, Alt, Windows) also go by virtual-key code: their
        // codes are the same on every layout, and Windows' keyboard hook can report
        // the "extended" flag wrongly for them (Right Shift in particular). Replayed
        // by scan code, that turns Shift into a key apps don't recognise as Shift,
        // so Shift+Enter arrived as a plain Enter.
        bool modifier = vk is >= 0x10 and <= 0x12 or >= 0xA0 and <= 0xA5 or 0x5B or 0x5C;
        if (modifier) ext = vk is 0xA3 or 0xA5 or 0x5B or 0x5C; // right Ctrl, right Alt, Windows keys
        bool byVk = modifier || scan == 0 || vk == 0x13 || (vk >= 0xA6 && vk <= 0xB7);
        var ki = new KEYBDINPUT
        {
            wVk = byVk ? vk : (ushort)0,
            wScan = (ushort)(scan & 0xFF),
            dwFlags = (byVk ? 0 : KEYEVENTF_SCANCODE) | (ext ? KEYEVENTF_EXTENDEDKEY : 0) | (up ? KEYEVENTF_KEYUP : 0),
        };
        return new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = ki } };
    }

    private static INPUT Mouse(uint flags, uint data) =>
        new() { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data } } };

    /// <summary>Lets go of everything the host was holding, so nothing stays stuck after a disconnect.</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            foreach (var (vk, scan, ext) in _keysDown.Values) InputSink.Send(KeyInput(vk, scan, ext, up: true));
            _keysDown.Clear();
            for (int i = 0; i < _buttonsDown.Length; i++) if (_buttonsDown[i]) Button(i, false);
            SetActive(false);
        }
    }
}
