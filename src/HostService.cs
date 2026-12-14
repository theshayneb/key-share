using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace KeyShare;

/// <summary>Where a joined PC sits: which side of this screen, and how far along that side (1 = next to it).</summary>
internal readonly record struct Place(Side Side, int Order);

/// <summary>
/// Runs on the PC whose keyboard and mouse are shared. Any number of other PCs
/// can join with the share code; each keeps its own link, so they never push
/// each other off. Joined PCs are placed by side and order: two PCs on the
/// left sit in a row, the first next to this screen and the second beyond it.
/// Input goes to one of them at a time, the "active" one.
/// </summary>
internal sealed class HostService : IDisposable
{
    private readonly string _code;
    private readonly Func<string, Place> _placeOf;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, SecureLink> _links = new(StringComparer.OrdinalIgnoreCase);
    private TcpListener? _listener;
    private Socket? _udp;
    private volatile SecureLink? _activeLink;

    /// <summary>The PC that has control, or null for this one. Setting it raises <see cref="ActiveChanged"/>.</summary>
    private SecureLink? _active
    {
        get => _activeLink;
        set
        {
            var old = Interlocked.Exchange(ref _activeLink, value);
            if (old != value)
            {
                try { ActiveChanged?.Invoke(old?.PeerName, value?.PeerName); }
                catch (Exception ex) { Log.Error("Active PC changed", ex); }
            }
        }
    }

    /// <summary>Control moved: from PC (null = this one), to PC (null = this one). Raised on hook or network threads; keep it quick.</summary>
    public event Action<string?, string?>? ActiveChanged;

    public event Action<string>? Status;
    public event Action<string, string>? Connected;   // peer name, its KeyShare version ("" if too old to say)
    public event Action<string, bool>? Disconnected;  // peer name, whether it was the active one
    public event Action<string, bool>? StallChanged;  // peer name, stalled (only for the active one)
    /// <summary>The active PC handed control back to this one: the side it's on, and where along the edge.</summary>
    public event Action<Side, float>? ReturnedHome;
    public event Action<byte[]>? ClipboardChunk;      // raised on a network thread
    public event Action<string, string>? NoticeReceived; // peer name, note to show
    public event Action<string, string, int>? MonitorWillSwitch; // peer name, monitor, input code
    public event Action<string>? SharedKeyPressed; // peer name

    /// <param name="placeOf">Where a PC (by name) sits. Called from network threads.</param>
    public HostService(string code, Func<string, Place> placeOf)
    {
        _code = code;
        _placeOf = placeOf;
    }

    // ---- Who is connected -------------------------------------------------

    public bool IsConnected { get { lock (_gate) return _links.Count > 0; } }

    public IReadOnlyList<string> PeerNames { get { lock (_gate) return _links.Keys.OrderBy(n => n).ToList(); } }

    public string? ActiveName => _active?.PeerName;
    /// <summary>The PC with control isn't answering at the moment.</summary>
    public bool ActiveStalled => _activeLink is { IsStalled: true };

    /// <summary>Usable PCs on one side, nearest first.</summary>
    private List<SecureLink> Row(Side side)
    {
        lock (_gate)
            return _links.Values.Where(l => !l.IsStalled && _placeOf(l.PeerName).Side == side)
                .OrderBy(l => _placeOf(l.PeerName).Order).ThenBy(l => l.PeerName).ToList();
    }

    /// <summary>Is there a usable PC off this side of the screen?</summary>
    public bool HasPeerOn(Side side) => Row(side).Count > 0;

    // ---- Sending ------------------------------------------------------------

    /// <summary>Input goes to the active PC only.</summary>
    public void Send(byte[] message) => _active?.Send(message);

    public void SendAll(byte[] message) { foreach (var l in Snapshot()) l.Send(message); }

    public void SendBulkAll(byte[] message) { foreach (var l in Snapshot()) l.SendBulk(message); }

    private List<SecureLink> Snapshot() { lock (_gate) return _links.Values.ToList(); }

    // ---- Moving between PCs -------------------------------------------------

    /// <summary>The mouse left this screen across <paramref name="side"/>: hand control to the nearest PC there.</summary>
    public bool EnterFromHome(Side side, float along)
    {
        var first = Row(side).FirstOrDefault();
        if (first == null) return false;
        _active = first;
        first.Send(Protocol.Enter(EnterAt.NearEdge, side, along));
        return true;
    }

    /// <summary>
    /// The switch key: moves to the next PC (left side first, nearest first, then
    /// right, above, below), entering in the middle of its screen.
    /// </summary>
    /// <returns>false when there's no next PC, meaning control goes back home.</returns>
    public bool CycleNext()
    {
        var all = new[] { Side.Left, Side.Right, Side.Top, Side.Bottom }.SelectMany(Row).ToList();
        var current = _active;
        int i = current == null ? -1 : all.IndexOf(current);
        current?.Send(Protocol.Leave);
        _active = null;
        if (i + 1 >= all.Count) return false;
        var next = all[i + 1];
        _active = next;
        next.Send(Protocol.Enter(EnterAt.Center, _placeOf(next.PeerName).Side, 0.5f));
        return true;
    }

    /// <summary>Takes control back from the active PC (switch key, lock, stall).</summary>
    public void LeaveActive(bool tellIt)
    {
        var a = _active;
        _active = null;
        if (tellIt) a?.Send(Protocol.Leave);
    }

    private void OnMessage(SecureLink from, byte[] m)
    {
        switch ((Msg)m[0])
        {
            case Msg.Return when m.Length >= 5:
                // The active PC's edge towards this screen: go to the PC before it, or home.
                if (from != _active) return;
                float back = BinaryPrimitives.ReadSingleLittleEndian(m.AsSpan(1));
                var place = _placeOf(from.PeerName);
                var row = Row(place.Side);
                int i = row.IndexOf(from);
                if (i > 0)
                {
                    _active = row[i - 1];
                    row[i - 1].Send(Protocol.Enter(EnterAt.FarEdge, place.Side, back));
                }
                else
                {
                    _active = null;
                    ReturnedHome?.Invoke(place.Side, back);
                }
                break;

            case Msg.Onward when m.Length >= 5:
                // The active PC's far edge: go on to the next PC in the row, if there is one.
                if (from != _active) return;
                var p = _placeOf(from.PeerName);
                var r = Row(p.Side);
                int k = r.IndexOf(from);
                if (k < 0 || k + 1 >= r.Count) return;
                from.Send(Protocol.Leave);
                _active = r[k + 1];
                r[k + 1].Send(Protocol.Enter(EnterAt.NearEdge, p.Side, BinaryPrimitives.ReadSingleLittleEndian(m.AsSpan(1))));
                break;

            case Msg.Clip:
                ClipboardChunk?.Invoke(m);
                // Pass it on to the other joined PCs too, so all of them share one clipboard.
                foreach (var l in Snapshot()) if (l != from) l.SendBulk(m);
                break;

            case Msg.Activity:
                Power.OtherPcActive();
                break;

            case Msg.MonitorWillSwitch when m.Length >= 3:
                MonitorWillSwitch?.Invoke(from.PeerName, System.Text.Encoding.UTF8.GetString(m, 3, m.Length - 3),
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(1)));
                break;

            case Msg.SharedKeyPressed:
                SharedKeyPressed?.Invoke(from.PeerName);
                break;

            case Msg.Notice:
                NoticeReceived?.Invoke(from.PeerName, System.Text.Encoding.UTF8.GetString(m, 1, m.Length - 1));
                break;
        }
    }

    // ---- Connections ----------------------------------------------------------

    /// <summary>Drops every link (after waking from sleep, they're probably dead). The other PCs reconnect.</summary>
    public void DropLinks() { foreach (var l in Snapshot()) l.Close("woke from sleep"); }

    // At most a few handshakes at once, and a failed one keeps its slot for a second:
    // a stray or slow connection can't hold up the real one, and guessing codes stays slow.
    private readonly SemaphoreSlim _handshakes = new(4);

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Any, Protocol.TcpPort);
        _listener.Start();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        StartFastPath();
        _ = Task.Run(() => Discovery.RespondAsync(s => Status?.Invoke(s), _cts.Token));
        Status?.Invoke("Waiting for the other PCs to join…");
    }

    /// <summary>
    /// The fast mouse path: a UDP socket on the same port number. Each joined PC sends a
    /// small encrypted "here I am" every second; that tells us where to send mouse
    /// movement over UDP (see SecureLink). If this can't start, everything still goes over TCP.
    /// </summary>
    private void StartFastPath()
    {
        try
        {
            var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // Without this, Windows reports an earlier datagram that couldn't be delivered as an error on the next receive.
            try { udp.IOControl(unchecked((int)0x9800000C) /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null); } catch { }
            udp.Bind(new IPEndPoint(IPAddress.Any, Protocol.TcpPort));
            _udp = udp;
            _ = Task.Run(() => FastReceiveLoopAsync(udp, _cts.Token));
        }
        catch (Exception ex)
        {
            Log.Info($"Fast mouse path unavailable ({ex.Message}); the mouse goes over the normal connection only");
        }
    }

    private async Task FastReceiveLoopAsync(Socket udp, CancellationToken ct)
    {
        var buf = new byte[2048];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            SocketReceiveFromResult r;
            try { r = await udp.ReceiveFromAsync(buf, SocketFlags.None, any, ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }
            int len = r.ReceivedBytes;
            foreach (var link in Snapshot())
            {
                var plain = link.OpenDatagram(buf.AsSpan(0, len));
                if (plain == null) continue;
                if (plain.Length > 0 && plain[0] == (byte)Msg.FastPunch)
                    link.SetUdpPeer(r.RemoteEndPoint, SendDatagram);
                break;
            }
        }
    }

    private void SendDatagram(byte[] d, EndPoint to)
    {
        // Called from the keyboard and mouse hook: never wait on the network.
        _udp?.SendTo(d, SocketFlags.None, to);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener!.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { Log.Error("Accept", ex); await Task.Delay(500, CancellationToken.None); continue; }
            _ = HandshakeAsync(tcp, ct); // each in parallel, so one slow connection doesn't block the next
        }
    }

    private async Task HandshakeAsync(TcpClient tcp, CancellationToken ct)
    {
        string from = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        try { await _handshakes.WaitAsync(ct); }
        catch (OperationCanceledException) { tcp.Dispose(); return; }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var link = await SecureLink.EstablishAsync(tcp, _code, isHost: true, timeout.Token);
            Adopt(link);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            tcp.Dispose();
        }
        catch (Exception ex)
        {
            tcp.Dispose();
            Log.Info($"Refused {from}: {ex.Message}");
            if (ex is WrongCodeException) Status?.Invoke($"Refused {from}: wrong share code.");
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { } // slows down guessing
        }
        finally
        {
            _handshakes.Release();
        }
    }

    private void Adopt(SecureLink link)
    {
        SecureLink? old;
        lock (_gate)
        {
            // Only the same PC reconnecting replaces a link; other PCs keep theirs.
            _links.TryGetValue(link.PeerName, out old);
            _links[link.PeerName] = link;
        }
        bool keepControl = false;
        if (old != null)
        {
            // The same PC reconnected (often its old connection got stuck). If it had control,
            // it keeps it on the new connection, so typing carries on there instead of
            // vanishing into the old one.
            keepControl = _activeLink == old;
            old.Close($"it reconnected from {link.PeerAddress}");
        }
        link.StallChanged += stalled => { if (_active == link) StallChanged?.Invoke(link.PeerName, stalled); };
        link.Start(m => OnMessage(link, m));
        if (keepControl)
        {
            _active = link;
            link.Send(Protocol.Enter(EnterAt.Resume, _placeOf(link.PeerName).Side, 0.5f));
            Log.Info($"{link.PeerName} reconnected while it had control; it keeps control");
        }
        Log.Info($"Connected to {link.PeerName} ({link.PeerAddress}, KeyShare {(link.PeerVersion.Length > 0 ? link.PeerVersion : "older than 1.1.2")})");
        Connected?.Invoke(link.PeerName, link.PeerVersion);
        link.Completion.ContinueWith(_ =>
        {
            Log.Info($"Disconnected from {link.PeerName} after {link.Uptime}: {link.CloseReason}");
            bool removed, wasActive = false;
            lock (_gate)
            {
                removed = _links.TryGetValue(link.PeerName, out var current) && current == link && _links.Remove(link.PeerName);
            }
            if (_active == link) { _active = null; wasActive = true; }
            if (removed || wasActive) Disconnected?.Invoke(link.PeerName, wasActive);
        }, TaskScheduler.Default);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        try { _udp?.Dispose(); } catch { }
        _active = null;
        foreach (var l in Snapshot()) l.Close("KeyShare was stopped");
        lock (_gate) _links.Clear();
    }
}
