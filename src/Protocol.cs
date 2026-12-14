using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace KeyShare;

/// <summary>Where the other PC sits relative to the host's screen.</summary>
internal enum Side : byte { Left = 0, Right = 1, Top = 2, Bottom = 3 }

/// <summary>Where the pointer appears on a PC that gets control.</summary>
internal enum EnterAt : byte
{
    NearEdge = 0, // the edge facing the sharing PC (coming from it, or from a PC nearer to it)
    Center = 1,   // the switch key
    FarEdge = 2,  // the edge facing away (coming back from a PC further along the row)
    Resume = 3,   // stay where the pointer is (the same PC reconnected and keeps control)
}

internal enum Msg : byte
{
    Move = 1,     // host -> client: int16 dx, int16 dy
    Button = 2,   // host -> client: byte button (0 L, 1 R, 2 M, 3 X1, 4 X2), byte down
    Wheel = 3,    // host -> client: int16 delta, byte horizontal
    Key = 4,      // host -> client: uint16 vk, uint16 scan, byte flags (1 = up, 2 = extended)
    Enter = 5,    // host -> client: byte EnterAt, byte side, float position along the edge (0..1)
    Leave = 6,    // host -> client: control went back to the host
    Return = 7,   // client -> host: float position along the edge (0..1)
    Ping = 8,     // either way, every second: uint32 number. Answered with Pong.
    Pong = 11,    // answer to Ping: the same number. Shows the link is really moving.
    Clip = 9,     // either way: one chunk of clipboard contents (see ClipboardSync)
    Activity = 10, // either way: "someone is using me", so the other PC doesn't time out
    Onward = 13,  // client -> host: the pointer went off the far edge (away from the host), float position along it
    MonitorInput = 14, // host -> client: uint16 input code, then UTF-8 monitor name: "switch that monitor's input, if you can see it"
    MonitorWillSwitch = 16, // client -> host: uint16 input code, then UTF-8 monitor name: "I'm about to switch it"
    SharedKey = 17,     // host -> client: byte modifiers, byte key (0 = none): the host's input key, to listen for too
    SharedKeyPressed = 18, // client -> host: that key was pressed on this PC's own keyboard
    Notice = 15,  // client -> host: UTF-8 note to show (for example why control came back)
    FastHello = 19, // client -> host: "I can take mouse movement as running totals, also over UDP" (1.8.0+)
    MoveTotal = 20, // host -> client, over TCP and UDP: uint32 number, int32 x total, int32 y total (see SecureLink)
    FastPunch = 21, // client -> host, UDP only, every second: "here's where to send UDP to me"
    Bye = 12,     // either way, just before closing on purpose: UTF-8 reason (for the other PC's log)
    Hello = 0x10, // handshake: UTF-8 machine name, then NUL and the KeyShare version (1.1.2+)
}

internal static class Protocol
{
    public const int TcpPort = 47832;
    public const int DiscoveryPort = 47833;
    public static readonly byte[] DiscoverQuery = "KSDISCOVER1"u8.ToArray();
    public const string DiscoverReplyPrefix = "KSHOST1|";

    public static readonly byte[] Leave = [(byte)Msg.Leave];

    public static byte[] Ping(uint n) { var b = new byte[5]; b[0] = (byte)Msg.Ping; BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(1), n); return b; }
    public static byte[] Pong(byte[] ping) { var b = (byte[])ping.Clone(); b[0] = (byte)Msg.Pong; return b; }
    public static readonly byte[] Activity = [(byte)Msg.Activity];

    public static byte[] Move(int dx, int dy)
    {
        var b = new byte[5];
        b[0] = (byte)Msg.Move;
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(1), (short)Math.Clamp(dx, short.MinValue, short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(3), (short)Math.Clamp(dy, short.MinValue, short.MaxValue));
        return b;
    }

    public static readonly byte[] FastHello = [(byte)Msg.FastHello];
    public static readonly byte[] FastPunch = [(byte)Msg.FastPunch];

    public static byte[] MoveTotal(uint n, int x, int y)
    {
        var b = new byte[13];
        b[0] = (byte)Msg.MoveTotal;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(1), n);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(5), x);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(9), y);
        return b;
    }

    /// <summary>A click plus where the mouse was (as totals) when it happened, so a late click lands in the right place.</summary>
    public static byte[] ButtonAt(byte[] button, uint n, int x, int y)
    {
        var b = new byte[15];
        b[0] = button[0]; b[1] = button[1]; b[2] = button[2];
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(3), n);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(7), x);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(11), y);
        return b;
    }

    public static byte[] Button(int button, bool down) => [(byte)Msg.Button, (byte)button, down ? (byte)1 : (byte)0];

    public static byte[] Wheel(int delta, bool horizontal)
    {
        var b = new byte[4];
        b[0] = (byte)Msg.Wheel;
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(1), (short)delta);
        b[3] = horizontal ? (byte)1 : (byte)0;
        return b;
    }

    public static byte[] Key(int vk, int scan, bool up, bool extended)
    {
        var b = new byte[6];
        b[0] = (byte)Msg.Key;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), (ushort)vk);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(3), (ushort)scan);
        b[5] = (byte)((up ? 1 : 0) | (extended ? 2 : 0));
        return b;
    }

    public static byte[] Enter(EnterAt at, Side side, float along)
    {
        var b = new byte[7];
        b[0] = (byte)Msg.Enter;
        b[1] = (byte)at;
        b[2] = (byte)side;
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(3), along);
        return b;
    }

    public static byte[] Onward(float along)
    {
        var b = new byte[5];
        b[0] = (byte)Msg.Onward;
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(1), along);
        return b;
    }

    public static byte[] Return(float along)
    {
        var b = new byte[5];
        b[0] = (byte)Msg.Return;
        BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(1), along);
        return b;
    }

    public static byte[] Hello(string name, string version)
    {
        var n = Encoding.UTF8.GetBytes((name.Length > 60 ? name[..60] : name) + "\0" + version);
        var b = new byte[1 + n.Length];
        b[0] = (byte)Msg.Hello;
        n.CopyTo(b, 1);
        return b;
    }

    /// <returns>The other PC's name, and its KeyShare version ("" if it's older than 1.1.2 and doesn't say).</returns>
    public static (string name, string version) ParseHello(byte[] m)
    {
        if (m.Length < 1 || m[0] != (byte)Msg.Hello) throw new InvalidDataException("Bad hello");
        var parts = Encoding.UTF8.GetString(m, 1, m.Length - 1).Split('\0', 2);
        return (parts[0], parts.Length > 1 ? parts[1] : "");
    }

    public static byte[] MonitorInput(string monitor, int input)
    {
        var n = Encoding.UTF8.GetBytes(monitor);
        var b = new byte[3 + n.Length];
        b[0] = (byte)Msg.MonitorInput;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), (ushort)input);
        n.CopyTo(b, 3);
        return b;
    }

    public static byte[] MonitorWillSwitch(string monitor, int input)
    {
        var b = MonitorInput(monitor, input);
        b[0] = (byte)Msg.MonitorWillSwitch;
        return b;
    }

    public static byte[] SharedKey(SwitchKey? key) =>
        [(byte)Msg.SharedKey, (byte)(key is { IsMouse: false } k ? k.Mods : 0), (byte)(key is { IsMouse: false } k2 ? k2.Vk : 0)];

    public static readonly byte[] SharedKeyPressed = [(byte)Msg.SharedKeyPressed];

    public static byte[] Notice(string text)
    {
        var t = Encoding.UTF8.GetBytes(text.Length > 250 ? text[..250] : text);
        var b = new byte[1 + t.Length];
        b[0] = (byte)Msg.Notice;
        t.CopyTo(b, 1);
        return b;
    }

    public static byte[] Bye(string reason)
    {
        var r = Encoding.UTF8.GetBytes(reason.Length > 200 ? reason[..200] : reason);
        var b = new byte[1 + r.Length];
        b[0] = (byte)Msg.Bye;
        r.CopyTo(b, 1);
        return b;
    }

    // ---- Share codes ----------------------------------------------------

    // No 0/O or 1/I so codes are easy to read aloud and type.
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    /// <summary>A new random code, 8 characters (40 bits), shown as XXXX-XXXX.</summary>
    public static string NewCode()
    {
        Span<char> c = stackalloc char[8];
        for (int i = 0; i < c.Length; i++) c[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return Normalize(new string(c));
    }

    /// <summary>Uppercases, drops spaces and dashes, and formats as XXXX-XXXX.</summary>
    public static string Normalize(string code)
    {
        var sb = new StringBuilder();
        foreach (char c in code.ToUpperInvariant())
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
        var s = sb.ToString();
        return s.Length == 8 ? s[..4] + "-" + s[4..] : s;
    }

    public static bool IsValidCode(string normalized) =>
        normalized.Length == 9 && normalized[4] == '-' &&
        normalized.Replace("-", "").All(c => Alphabet.Contains(c));
}
