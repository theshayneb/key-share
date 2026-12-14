using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace KeyShare;

/// <summary>The share code did not match on the other side.</summary>
internal sealed class WrongCodeException(string message) : Exception(message);

/// <summary>
/// An encrypted, authenticated TCP link between host and client.
///
/// Handshake: both sides send an ephemeral P-256 public key, derive a shared
/// secret with ECDH, and mix in the share code to get one AES-256-GCM key per
/// direction. The first encrypted frame each way is a Hello; if the codes
/// differ, the Hello does not decrypt and the link is refused. Someone who
/// only listens on the network learns nothing, and someone without the code
/// cannot connect.
/// </summary>
internal sealed class SecureLink : IDisposable
{
    private static readonly byte[] Magic = "KSH3"u8.ToArray();
    private const int TagSize = 16;
    private const int MaxFrame = ushort.MaxValue;
    /// <summary>
    /// Silence this long means the other PC is really gone (asleep, off the
    /// network). Wi-Fi often goes quiet for several seconds and TCP carries on
    /// afterwards, so this is generous; shorter gaps are handled by the stall
    /// detection instead, without dropping the connection.
    /// </summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);
    /// <summary>Mouse movement older than this when it finally goes out is dropped, so the pointer doesn't lurch after a hiccup.</summary>
    private const long StaleMoveMs = 500;
    private static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(1);
    /// <summary>No answer to our pings for this long: the network is stuck (Wi-Fi, VPN…).</summary>
    private static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(2.5);

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly AesGcm _enc, _dec;
    private readonly byte[] _sendNonce = new byte[12], _recvNonce = new byte[12];
    private ulong _sendCounter, _recvCounter;
    private readonly Channel<(byte[] msg, long queuedAt)> _outbox = Channel.CreateUnbounded<(byte[], long)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly long[] _pingSentAt = new long[64];
    private long _worstDelay, _delayWindowStart = Environment.TickCount64;
    private int _droppedMoves;
    private readonly List<int> _delays = [];
    // Clipboard chunks. Sent only when no input is waiting, so a big copy never delays the mouse.
    private readonly Channel<byte[]> _bulk = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private long _lastReceive = Environment.TickCount64;
    private long _lastPong = Environment.TickCount64;
    private uint _pingNumber;
    private bool _stalled;

    /// <summary>Raised (on a background thread) when the link gets stuck and when it recovers.</summary>
    public event Action<bool>? StallChanged;
    public bool IsStalled => _stalled;
    private int _disposed;

    public string PeerName { get; private set; } = "";
    /// <summary>The other PC's KeyShare version, or "" if it's too old to say.</summary>
    public string PeerVersion { get; private set; } = "";
    public static string MyVersion => Updater.Current.ToString(3);

    private readonly long _startedAt = Environment.TickCount64;
    private string? _closeReason;

    /// <summary>Why the link ended, in plain words (set once, by whatever ended it first).</summary>
    public string CloseReason => _closeReason ?? "closed";

    /// <summary>How long the link was up, for the log.</summary>
    public string Uptime
    {
        get
        {
            var t = TimeSpan.FromMilliseconds(Environment.TickCount64 - _startedAt);
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min" : $"{t.Seconds} s";
        }
    }

    private void SetReason(string reason) => Interlocked.CompareExchange(ref _closeReason, reason, null);

    /// <summary>Plain-words reason for a network error.</summary>
    private static string Describe(Exception ex)
    {
        var se = ex as SocketException ?? ex.InnerException as SocketException;
        return se?.SocketErrorCode switch
        {
            SocketError.ConnectionReset => "the connection was reset (by the other PC, a VPN or a firewall)",
            SocketError.ConnectionAborted => "this PC's network stack aborted the connection (often a VPN or firewall)",
            SocketError.TimedOut => "the network stopped delivering (TCP timeout)",
            SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown => "the network went away",
            not null => $"network error {se.SocketErrorCode}",
            _ => ex is EndOfStreamException ? "the other PC closed the connection" : ex.Message,
        };
    }

    /// <summary>Closes on purpose, telling the other PC why (best effort) so both logs agree.</summary>
    public void Close(string reason)
    {
        SetReason(reason);
        if (Volatile.Read(ref _disposed) != 0) return;
        Send(Protocol.Bye(reason));
        _ = Task.Delay(300).ContinueWith(_ => Dispose(), TaskScheduler.Default); // let the Bye go out
    }
    public string PeerAddress { get; }
    /// <summary>The other PC's address and port, as connected to.</summary>
    public System.Net.IPEndPoint? RemoteEndPoint { get; }
    public Task Completion { get; private set; } = Task.CompletedTask;

    private SecureLink(TcpClient tcp, byte[] sendKey, byte[] recvKey)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _enc = new AesGcm(sendKey, TagSize);
        _dec = new AesGcm(recvKey, TagSize);
        // The fast mouse path (UDP) gets keys of its own, made from the same secret.
        _udpEnc = new AesGcm(HKDF.DeriveKey(HashAlgorithmName.SHA256, sendKey, 32, null, "KeyShare/1 udp"u8.ToArray()), TagSize);
        _udpDec = new AesGcm(HKDF.DeriveKey(HashAlgorithmName.SHA256, recvKey, 32, null, "KeyShare/1 udp"u8.ToArray()), TagSize);
        PeerAddress = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        RemoteEndPoint = tcp.Client.RemoteEndPoint as System.Net.IPEndPoint;
    }

    public static async Task<SecureLink> EstablishAsync(TcpClient tcp, string code, bool isHost, CancellationToken ct)
    {
        tcp.NoDelay = true;
        KeepTrying(tcp.Client);
        var stream = tcp.GetStream();

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] mine = ecdh.PublicKey.ExportSubjectPublicKeyInfo();
        await WriteBlobAsync(stream, mine, ct);
        byte[] theirs = await ReadBlobAsync(stream, ct);

        var (sendKey, recvKey) = DeriveKeys(ecdh, mine, theirs, code, isHost);
        var link = new SecureLink(tcp, sendKey, recvKey);
        try
        {
            byte[] hello = Protocol.Hello(Environment.MachineName, MyVersion);
            if (isHost)
            {
                byte[] first;
                try { first = await link.ReadFrameAsync(ct); }
                catch (CryptographicException) { throw new WrongCodeException("The other PC used a different share code."); }
                (link.PeerName, link.PeerVersion) = Protocol.ParseHello(first);
                await link.WriteFrameAsync(hello, ct);
            }
            else
            {
                await link.WriteFrameAsync(hello, ct);
                byte[] reply;
                try { reply = await link.ReadFrameAsync(ct); }
                catch (EndOfStreamException) { throw new WrongCodeException("The host rejected the share code."); }
                catch (IOException) { throw new WrongCodeException("The host rejected the share code."); }
                (link.PeerName, link.PeerVersion) = Protocol.ParseHello(reply);
            }
            return link;
        }
        catch
        {
            link.Dispose();
            throw;
        }
    }

    /// <summary>
    /// By default Windows gives up on a connection after about 20 seconds without an
    /// answer ("TCP timeout"), even when the network comes back a moment later, as Wi-Fi
    /// and VPNs often do. Let it keep retrying for a minute instead, longer than the
    /// 45-second silence after which KeyShare itself gives up, so short outages are
    /// ridden out and the connection just carries on.
    /// </summary>
    private static void KeepTrying(Socket socket)
    {
        try
        {
            const SocketOptionName TCP_MAXRT = (SocketOptionName)5; // seconds
            socket.SetSocketOption(SocketOptionLevel.Tcp, TCP_MAXRT, 60);
        }
        catch (Exception ex)
        {
            Log.Info($"Couldn't lengthen the network retry time: {ex.Message}");
        }
    }

    private static (byte[] send, byte[] recv) DeriveKeys(ECDiffieHellman ecdh, byte[] mine, byte[] theirs, string code, bool isHost)
    {
        using var other = ECDiffieHellman.Create();
        other.ImportSubjectPublicKeyInfo(theirs, out _);
        byte[] shared = ecdh.DeriveKeyFromHash(other.PublicKey, HashAlgorithmName.SHA256);

        byte[] clientPub = isHost ? theirs : mine;
        byte[] hostPub = isHost ? mine : theirs;
        byte[] transcript = SHA256.HashData(Concat(clientPub, hostPub));
        byte[] salt = SHA256.HashData(Encoding.UTF8.GetBytes("KeyShare/1 share code " + code));

        byte[] c2h = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt, Concat("client->host"u8.ToArray(), transcript));
        byte[] h2c = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt, Concat("host->client"u8.ToArray(), transcript));
        return isHost ? (h2c, c2h) : (c2h, h2c);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        a.CopyTo(r, 0);
        b.CopyTo(r, a.Length);
        return r;
    }

    private static async Task WriteBlobAsync(NetworkStream s, byte[] data, CancellationToken ct)
    {
        var buf = new byte[Magic.Length + 2 + data.Length];
        Magic.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(Magic.Length), (ushort)data.Length);
        data.CopyTo(buf, Magic.Length + 2);
        await s.WriteAsync(buf, ct);
    }

    private static async Task<byte[]> ReadBlobAsync(NetworkStream s, CancellationToken ct)
    {
        var head = new byte[Magic.Length + 2];
        await s.ReadExactlyAsync(head, ct);
        if (!head.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException("The other side is not KeyShare (or is a different version).");
        int len = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(Magic.Length));
        if (len is < 16 or > 1024) throw new InvalidDataException("Bad key length.");
        var data = new byte[len];
        await s.ReadExactlyAsync(data, ct);
        return data;
    }

    // ---- Frames ---------------------------------------------------------

    private byte[] Seal(byte[] plain)
    {
        var frame = new byte[2 + plain.Length + TagSize];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)(plain.Length + TagSize));
        BinaryPrimitives.WriteUInt64LittleEndian(_sendNonce.AsSpan(4), _sendCounter++);
        _enc.Encrypt(_sendNonce, plain, frame.AsSpan(2, plain.Length), frame.AsSpan(2 + plain.Length, TagSize));
        return frame;
    }

    private byte[] Open(byte[] data)
    {
        var plain = new byte[data.Length - TagSize];
        BinaryPrimitives.WriteUInt64LittleEndian(_recvNonce.AsSpan(4), _recvCounter++);
        _dec.Decrypt(_recvNonce, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length, TagSize), plain);
        return plain;
    }

    private async Task WriteFrameAsync(byte[] plain, CancellationToken ct) => await _stream.WriteAsync(Seal(plain), ct);

    private async Task<byte[]> ReadFrameAsync(CancellationToken ct)
    {
        var head = new byte[2];
        await _stream.ReadExactlyAsync(head, ct);
        int len = BinaryPrimitives.ReadUInt16LittleEndian(head);
        if (len is < TagSize + 1 or > MaxFrame) throw new InvalidDataException("Bad frame length.");
        var data = new byte[len];
        await _stream.ReadExactlyAsync(data, ct);
        return Open(data);
    }

    // ---- Running link ---------------------------------------------------

    /// <summary>Queue a message. Safe to call from any thread, never blocks.</summary>
    public void Send(byte[] message)
    {
        if (_fastMoves && message.Length > 0)
        {
            if (message[0] == (byte)Msg.Move && message.Length >= 5)
            {
                byte[] total;
                lock (_moveGate)
                {
                    _moveN++;
                    _moveX += BinaryPrimitives.ReadInt16LittleEndian(message.AsSpan(1));
                    _moveY += BinaryPrimitives.ReadInt16LittleEndian(message.AsSpan(3));
                    total = Protocol.MoveTotal(_moveN, _moveX, _moveY);
                }
                _outbox.Writer.TryWrite((total, Environment.TickCount64));
                SendFast(total);
                return;
            }
            if (message[0] == (byte)Msg.Button && message.Length == 3)
                lock (_moveGate) message = Protocol.ButtonAt(message, _moveN, _moveX, _moveY);
        }
        _outbox.Writer.TryWrite((message, Environment.TickCount64));
    }

    // ---- Fast mouse path ------------------------------------------------------
    //
    // On Wi-Fi a lost packet holds up TCP for a second or more (it resends it, and
    // everything behind it waits), which froze the pointer and then made it jump.
    // So mouse movement also goes over UDP, where nothing waits for a lost packet.
    // Movement is sent as running totals ("x has moved 1234 in all") with a number:
    // a lost datagram costs nothing because the next one carries the total, and an
    // old one that turns up late is ignored. The same totals go over TCP as well, so
    // the mouse still works if UDP doesn't get through (a firewall), and clicks and
    // keys stay on TCP, in order, never lost. A click carries the totals at the
    // moment it happened, so a late click still lands where it was made.

    private readonly AesGcm _udpEnc, _udpDec;
    private readonly object _udpGate = new();
    private ulong _udpSendCounter, _udpRecvHighest;
    private bool _anyUdpReceived;
    private volatile bool _fastMoves;
    private readonly object _moveGate = new();
    private uint _moveN;
    private int _moveX, _moveY;
    private const double FastEveryMs = 4; // at most 250 datagrams a second, to spare Wi-Fi airtime
    private long _lastFastAt;
    private byte[]? _fastPending;
    private System.Threading.Timer? _fastTimer;
    private int _fastSent;

    /// <summary>Host: the client can take movement as totals (it said FastHello).</summary>
    public bool FastMoves => _fastMoves;
    /// <summary>Host: where to send UDP to the client, once its first FastPunch arrives.</summary>
    public System.Net.EndPoint? UdpPeer { get; private set; }
    private Action<byte[], System.Net.EndPoint>? _udpSend;

    /// <summary>Host: a FastPunch from this link's PC arrived from <paramref name="from"/>.</summary>
    public void SetUdpPeer(System.Net.EndPoint from, Action<byte[], System.Net.EndPoint> send)
    {
        _udpSend = send;
        if (from.Equals(UdpPeer)) return;
        bool first = UdpPeer == null;
        UdpPeer = from;
        Log.Info(first ? $"Fast mouse path to {PeerName} is working ({from})" : $"Fast mouse path to {PeerName} moved to {from}");
    }

    /// <summary>Encrypts one datagram: 8-byte number, then the sealed message.</summary>
    public byte[] SealDatagram(byte[] plain)
    {
        var d = new byte[8 + plain.Length + TagSize];
        var nonce = new byte[12];
        lock (_udpGate)
        {
            ulong n = ++_udpSendCounter;
            BinaryPrimitives.WriteUInt64LittleEndian(d, n);
            BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), n);
            _udpEnc.Encrypt(nonce, plain, d.AsSpan(8, plain.Length), d.AsSpan(8 + plain.Length, TagSize));
        }
        return d;
    }

    /// <summary>Decrypts a datagram from this link's PC. Null if it isn't one, or is a repeat or out of date.</summary>
    public byte[]? OpenDatagram(ReadOnlySpan<byte> d)
    {
        if (d.Length < 8 + 1 + TagSize) return null;
        ulong n = BinaryPrimitives.ReadUInt64LittleEndian(d);
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), n);
        var plain = new byte[d.Length - 8 - TagSize];
        lock (_udpGate)
        {
            if (n <= _udpRecvHighest) return null; // replayed or overtaken
            try { _udpDec.Decrypt(nonce, d.Slice(8, plain.Length), d.Slice(8 + plain.Length, TagSize), plain); }
            catch (CryptographicException) { return null; } // not from this PC
            _udpRecvHighest = n;
            if (!_anyUdpReceived)
            {
                _anyUdpReceived = true;
                if (plain.Length > 0 && plain[0] == (byte)Msg.MoveTotal) Log.Info($"Fast mouse path from {PeerName} is working");
            }
        }
        return plain;
    }

    /// <summary>Sends the latest totals over UDP, no more than every few milliseconds; the last one always goes.</summary>
    private void SendFast(byte[] total)
    {
        if (UdpPeer == null || _udpSend == null) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_moveGate)
        {
            if ((now - _lastFastAt) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < FastEveryMs)
            {
                _fastPending = total;
                _fastTimer ??= new System.Threading.Timer(_ => FlushFast());
                _fastTimer.Change((int)FastEveryMs, Timeout.Infinite);
                return;
            }
            _lastFastAt = now;
            _fastPending = null;
        }
        SendDatagram(total);
    }

    private void FlushFast()
    {
        byte[]? total;
        lock (_moveGate)
        {
            total = _fastPending;
            _fastPending = null;
            _lastFastAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        if (total != null) SendDatagram(total);
    }

    private void SendDatagram(byte[] plain)
    {
        var to = UdpPeer;
        var send = _udpSend;
        if (to == null || send == null || Volatile.Read(ref _disposed) != 0) return;
        try { send(SealDatagram(plain), to); Interlocked.Increment(ref _fastSent); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { /* TCP carries it anyway */ }
    }

    /// <summary>Queue a low-priority message, such as a clipboard chunk.</summary>
    public void SendBulk(byte[] message) => _bulk.Writer.TryWrite(message);

    /// <summary>Starts the reader, writer and watchdog. <see cref="Completion"/> finishes when the link drops.</summary>
    public void Start(Action<byte[]> onMessage) => Completion = RunAsync(onMessage);

    private async Task RunAsync(Action<byte[]> onMessage)
    {
        var ct = _cts.Token;
        var tasks = new[] { ReadLoopAsync(onMessage, ct), WriteLoopAsync(ct), WatchdogAsync(ct) };
        await Task.WhenAny(tasks);
        Dispose();
        try { await Task.WhenAll(tasks); } catch { /* already logged */ }
    }

    private async Task ReadLoopAsync(Action<byte[]> onMessage, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await ReadFrameAsync(ct);
                Interlocked.Exchange(ref _lastReceive, Environment.TickCount64);
                if (msg.Length == 0) continue;
                if (msg[0] == (byte)Msg.Ping) { Send(Protocol.Pong(msg)); continue; }
                if (msg[0] == (byte)Msg.Pong) { Interlocked.Exchange(ref _lastPong, Environment.TickCount64); NotePong(msg); continue; }
                if (msg[0] == (byte)Msg.FastHello)
                {
                    if (!_fastMoves) Log.Info($"{PeerName} takes mouse movement over the fast path too");
                    _fastMoves = true;
                    continue;
                }
                if (msg[0] == (byte)Msg.Bye) { SetReason("the other PC closed it: " + Encoding.UTF8.GetString(msg, 1, msg.Length - 1)); continue; }
                try { onMessage(msg); }
                catch (Exception ex) { Log.Error("Handling message", ex); }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // We closed it ourselves; the reason is already set.
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or SocketException)
        {
            SetReason(Describe(ex));
        }
        catch (CryptographicException)
        {
            SetReason("a message didn't decrypt (corrupted on the way)");
        }
        catch (Exception ex)
        {
            SetReason("error reading: " + ex.Message);
            Log.Error("Link read", ex);
        }
    }

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        var input = _outbox.Reader;
        var bulk = _bulk.Reader;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Input first, always; then one clipboard chunk; then check input again.
                if (input.TryRead(out var m))
                {
                    await WriteBatchAsync(m, input, ct);
                    continue;
                }
                if (bulk.TryRead(out var b)) { await WriteFrameAsync(b, ct); continue; }

                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(PingEvery);
                var a1 = input.WaitToReadAsync(wait.Token).AsTask();
                var a2 = bulk.WaitToReadAsync(wait.Token).AsTask();
                await Task.WhenAny(a1, a2);
                wait.Cancel(); // release whichever wait is still pending
                if (ct.IsCancellationRequested) break;
                bool ready = (a1.IsCompletedSuccessfully && a1.Result) || (a2.IsCompletedSuccessfully && a2.Result);
                if (!ready && a1.IsCompletedSuccessfully && a2.IsCompletedSuccessfully) break; // both closed
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            SetReason(Describe(ex));
        }
        catch (Exception ex)
        {
            SetReason("error sending: " + ex.Message);
            Log.Error("Link write", ex);
        }
    }

    /// <summary>
    /// Sends everything waiting, in one network write. Mouse moves queued back to back are
    /// added up into one move: a fast mouse produces hundreds a second, and on Wi-Fi or a
    /// VPN sending each on its own piles them up and makes the pointer lag and jump. Keys,
    /// clicks and the rest keep their order. Moves more than half a second old are dropped
    /// so the pointer doesn't lurch after a hiccup.
    /// </summary>
    private async Task WriteBatchAsync((byte[] msg, long queuedAt) first, ChannelReader<(byte[] msg, long queuedAt)> input, CancellationToken ct)
    {
        var frames = new List<byte[]>();
        int dx = 0, dy = 0;
        bool pendingMove = false;
        void FlushMove()
        {
            if (!pendingMove) return;
            frames.Add(Seal(Protocol.Move(dx, dy)));
            dx = dy = 0;
            pendingMove = false;
        }
        byte[]? pendingTotal = null;
        void Add((byte[] msg, long queuedAt) m)
        {
            if (m.msg[0] == (byte)Msg.MoveTotal)
            {
                pendingTotal = m.msg; // totals: only the newest in a row matters
                return;
            }
            if (pendingTotal != null) { frames.Add(Seal(pendingTotal)); pendingTotal = null; }
            if (m.msg[0] == (byte)Msg.Move && m.msg.Length >= 5)
            {
                if (Environment.TickCount64 - m.queuedAt > StaleMoveMs) { _droppedMoves++; return; }
                dx += BinaryPrimitives.ReadInt16LittleEndian(m.msg.AsSpan(1));
                dy += BinaryPrimitives.ReadInt16LittleEndian(m.msg.AsSpan(3));
                pendingMove = true;
                if (Math.Abs(dx) > 30000 || Math.Abs(dy) > 30000) FlushMove(); // stay within a move's range
                return;
            }
            FlushMove(); // keep the order: the moves so far, then this
            frames.Add(Seal(m.msg));
        }

        Add(first);
        while (frames.Count < 128 && input.TryRead(out var more)) Add(more);
        FlushMove();
        if (pendingTotal != null) frames.Add(Seal(pendingTotal));
        if (frames.Count == 0) return;
        if (frames.Count == 1) { await _stream.WriteAsync(frames[0], ct); return; }
        var all = new byte[frames.Sum(f => f.Length)];
        int at = 0;
        foreach (var f in frames) { f.CopyTo(all, at); at += f.Length; }
        await _stream.WriteAsync(all, ct);
    }

    /// <summary>Notes how long a ping took to come back.</summary>
    private void NotePong(byte[] pong)
    {
        if (pong.Length < 5) return;
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(pong.AsSpan(1));
        long sent = _pingSentAt[n & 63];
        if (sent == 0) return;
        long delay = Environment.TickCount64 - sent;
        if (delay > Interlocked.Read(ref _worstDelay)) Interlocked.Exchange(ref _worstDelay, delay);
        lock (_delays) _delays.Add((int)delay);
    }

    /// <summary>Once a minute, logs the network's worst delay if it was noticeable (helps spot Wi-Fi trouble).</summary>
    private void ReportDelays(long now)
    {
        if (now - _delayWindowStart < 60_000) return;
        long worst = Interlocked.Exchange(ref _worstDelay, 0);
        List<int> delays;
        lock (_delays) { delays = [.. _delays]; _delays.Clear(); }
        delays.Sort();
        int typical = delays.Count > 0 ? delays[delays.Count / 2] : 0;
        int slow = delays.Count(d => d >= 100);
        if (worst >= 300 || typical >= 30 || _droppedMoves > 0)
            Log.Info($"Network to {PeerName}: typical delay {typical} ms, worst {worst} ms, {slow} of {delays.Count} checks over 100 ms" +
                     (_droppedMoves > 0 ? $", {_droppedMoves} late mouse moves skipped" : ""));
        _droppedMoves = 0;
        _delayWindowStart = now;
    }

    private async Task WatchdogAsync(CancellationToken ct)
    {
        try
        {
            long lastPing = 0;
            Interlocked.Exchange(ref _lastPong, Environment.TickCount64);
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(250, ct);
                long now = Environment.TickCount64;
                if (now - lastPing >= PingEvery.TotalMilliseconds)
                {
                    uint n = unchecked(++_pingNumber);
                    _pingSentAt[n & 63] = now;
                    Send(Protocol.Ping(n)); // ahead of any queued clipboard data
                    ReportDelays(now);
                    lastPing = now;
                }

                bool stalled = now - Interlocked.Read(ref _lastPong) > StallAfter.TotalMilliseconds;
                if (stalled != _stalled)
                {
                    _stalled = stalled;
                    Log.Info(stalled ? $"Link to {PeerName} stalled: no answer for {StallAfter.TotalSeconds} s" : $"Link to {PeerName} recovered");
                    try { StallChanged?.Invoke(stalled); } catch (Exception ex) { Log.Error("Stall handler", ex); }
                }

                if (now - Interlocked.Read(ref _lastReceive) > IdleTimeout.TotalMilliseconds)
                {
                    SetReason($"nothing heard for {IdleTimeout.TotalSeconds:0} s (the other PC asleep or off the network?)");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        SetReason("closed by this PC");
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        _outbox.Writer.TryComplete();
        _bulk.Writer.TryComplete();
        try { _tcp.Dispose(); } catch { }
        try { _fastTimer?.Dispose(); } catch { }
        // The AES objects are left for the GC: a loop may still be finishing a frame.
    }
}
