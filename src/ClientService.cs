using System.Net;
using System.Net.Sockets;

namespace KeyShare;

/// <summary>
/// Runs on the PC being controlled: finds the host, connects with the share
/// code, plays its input, and reconnects on its own if the link drops.
/// </summary>
internal sealed class ClientService : IDisposable
{
    private readonly string _code;
    private readonly string _address;
    private readonly CancellationTokenSource _cts = new();
    private readonly InputInjector _injector = new();
    private volatile SecureLink? _link;

    public event Action<string>? Status;
    public event Action<byte[]>? ClipboardChunk; // raised on a network thread
    public bool IsConnected => _link != null;
    public event Action<bool>? ActiveChanged
    {
        add => _injector.ActiveChanged += value;
        remove => _injector.ActiveChanged -= value;
    }

    public event Action? ArrivedByKey
    {
        add => _injector.ArrivedByKey += value;
        remove => _injector.ArrivedByKey -= value;
    }

    /// <summary>"ip:port|name" of a host that worked, to save for next time.</summary>
    public event Action<string>? HostRemembered;
    private (IPEndPoint ep, string name)? _lastGood;

    public ClientService(string code, string address, string lastHost = "")
    {
        _code = code;
        _address = address.Trim();
        var parts = lastHost.Split('|', 2);
        if (parts.Length == 2 && IPEndPoint.TryParse(parts[0], out var ep)) _lastGood = (ep, parts[1]);
    }

    public void Start()
    {
        _inputThread = new Thread(InputLoop) { IsBackground = true, Name = "input playback", Priority = ThreadPriority.AboveNormal };
        _inputThread.Start();
        _ = Task.Run(() => RunAsync(_cts.Token));
    }

    public void Send(byte[] message) => _link?.Send(message);
    public void SendBulk(byte[] message) => _link?.SendBulk(message);

    /// <summary>Drops the link and reconnects right away (used after waking from sleep).</summary>
    public void Reconnect() => _link?.Close("woke from sleep");

    /// <summary>Connected: the other PC's name and KeyShare version ("" if too old to say).</summary>
    public event Action<string, string>? Connected;
    /// <summary>The sharing PC's input key (invalid = none), to listen for on this PC's own keyboard.</summary>
    public event Action<SwitchKey>? SharedKeyChanged;

    private async Task RunAsync(CancellationToken ct)
    {
        bool everConnected = false;
        SecureLink? next = null; // a fresh connection that replaced a stuck one
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var link = next ?? await ConnectAnyAsync(quiet: false, ct);
                next = null;
                if (link != null)
                {
                    everConnected = true;
                    next = await RunLinkAsync(link, ct);
                    if (next != null) continue; // switch straight over, no pause
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Error("Client loop", ex);
                Status?.Invoke($"Error: {Short(ex)}. Retrying…");
            }

            try { await Task.Delay(everConnected ? 300 : 2000, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// Connects to the host: first the address that worked last time (quicker than
    /// searching, and works where the search is blocked, as on some VPNs and routers),
    /// then whatever the search finds. Null if nothing answered.
    /// </summary>
    /// <param name="quiet">Leave the status line alone (a background attempt while still connected).</param>
    private async Task<SecureLink?> ConnectAnyAsync(bool quiet, CancellationToken ct)
    {
        if (_address.Length == 0 && _lastGood is { } last)
        {
            var link = await TryConnectAsync(last.ep, last.name, TimeSpan.FromSeconds(3), quiet, ct);
            if (link != null) return link;
        }
        var targets = await FindTargetsAsync(ct);
        if (targets.Count == 0 && !quiet)
        {
            Status?.Invoke(_address.Length > 0
                ? $"Can't find {_address}. Retrying…"
                : "Looking for the host… (is it sharing, and on the same network?)");
        }
        foreach (var (ep, name) in targets)
        {
            if (_address.Length == 0 && _lastGood is { } lg && lg.ep.Equals(ep)) continue; // just tried it
            var link = await TryConnectAsync(ep, name, TimeSpan.FromSeconds(5), quiet, ct);
            if (link != null) return link;
        }
        return null;
    }

    private async Task<SecureLink?> TryConnectAsync(IPEndPoint ep, string name, TimeSpan timeout, bool quiet, CancellationToken ct)
    {
        if (!quiet) Status?.Invoke($"Connecting to {name}…");
        try
        {
            return await ConnectAsync(ep, timeout, ct);
        }
        catch (WrongCodeException ex)
        {
            if (!quiet) Status?.Invoke($"{name}: {ex.Message} Check the code.");
            LogOnce($"Connect to {name} ({ep}): {ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogOnce($"Connect to {name} ({ep}) failed: {ex.Message}");
            if (!quiet) Status?.Invoke($"Couldn't connect to {name}: {Short(ex)}");
        }
        return null;
    }

    /// <summary>
    /// Runs a session until the link ends. Returns a fresh link if one replaced this
    /// one because it got stuck while the network still worked; otherwise null.
    /// </summary>
    private async Task<SecureLink?> RunLinkAsync(SecureLink link, CancellationToken ct)
    {
        var ep = link.RemoteEndPoint;
        _lastLogged = null;
        if (ep != null)
        {
            _lastGood = (ep, link.PeerName);
            HostRemembered?.Invoke($"{ep}|{link.PeerName}");
        }
        Status?.Invoke($"Connected to {link.PeerName}");
        Log.Info($"Connected to {link.PeerName} ({link.PeerAddress}, KeyShare {(link.PeerVersion.Length > 0 ? link.PeerVersion : "older than 1.1.2")})");
        Connected?.Invoke(link.PeerName, link.PeerVersion);
        link.StallChanged += stalled => Status?.Invoke(stalled
            ? $"The connection to {link.PeerName} is stuck (Wi-Fi or VPN?). Checking…"
            : $"Connected to {link.PeerName}");
        _link = link;
        _injector.RequestReturn = along => link.Send(Protocol.Return(along));
        _injector.RequestOnward = along => link.Send(Protocol.Onward(along));
        _injector.RequestNotice = text => link.Send(Protocol.Notice(text));
        _injector.ResetMoveTotals(); // a new link counts mouse movement from zero
        link.Start(m =>
        {
            if (m[0] == (byte)Msg.Clip) ClipboardChunk?.Invoke(m);
            else if (m[0] == (byte)Msg.Activity) Power.OtherPcActive();
            else if (m[0] == (byte)Msg.MonitorInput && m.Length >= 3) SwitchMonitorFor(link.PeerName, m);
            else if (m[0] == (byte)Msg.SharedKey && m.Length >= 3) SharedKeyChanged?.Invoke(new SwitchKey(m[1], m[2], 0));
            else _inputQueue.Add(m); // played on its own thread (see InputLoop)
        });

        SecureLink? replacement = null;
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var probe = ReplaceIfDeadAsync(link, fresh => replacement = fresh, stop.Token);
            var fast = FastPathAsync(link, stop.Token);
            await link.Completion;
            stop.Cancel();
            try { await probe; } catch (OperationCanceledException) { }
            try { await fast; } catch (OperationCanceledException) { }
        }

        _link = null;
        while (_inputQueue.TryTake(out _)) { } // input still waiting belongs to the old link
        _injector.ReleaseAll();
        if (!ct.IsCancellationRequested)
        {
            Log.Info($"Disconnected from {link.PeerName} after {link.Uptime}: {link.CloseReason}");
            if (replacement == null) Status?.Invoke($"Lost connection to {link.PeerName}. Reconnecting…");
        }
        return replacement;
    }

    /// <summary>
    /// A stuck link may be briefly delayed, or dead because the network changed under it
    /// (a VPN turning on or off, a different Wi-Fi). Waiting out the long timeout would
    /// look like a hang, so after 3 s stuck, try a fresh connection alongside it: if that
    /// works, the network is fine and the old link is dead, so switch over at once; if
    /// not, the network really is down, so keep waiting.
    /// </summary>
    private async Task ReplaceIfDeadAsync(SecureLink link, Action<SecureLink> replaced, CancellationToken ct)
    {
        long stuckSince = 0;
        while (!ct.IsCancellationRequested && !link.Completion.IsCompleted)
        {
            await Task.Delay(1000, ct);
            if (!link.IsStalled) { stuckSince = 0; continue; }
            long now = Environment.TickCount64;
            if (stuckSince == 0) stuckSince = now;
            if (now - stuckSince < 3000) continue;

            var fresh = await ConnectAnyAsync(quiet: true, ct);
            if (fresh == null) continue; // the network really is down; keep waiting
            if (link.Completion.IsCompleted || !link.IsStalled)
            {
                // The old link recovered (or ended) meanwhile.
                if (!link.Completion.IsCompleted) { fresh.Close("not needed: the old connection recovered"); continue; }
                replaced(fresh);
                return;
            }
            Log.Info($"The connection to {link.PeerName} was stuck but a new one works (the network changed: VPN or Wi-Fi?); switching to it");
            replaced(fresh);
            link.Close("the network changed; switched to a new connection");
            return;
        }
    }

    /// <summary>
    /// The fast mouse path (see SecureLink): tells the host this PC takes movement as
    /// totals, then sends a small encrypted "here I am" over UDP every second (which also
    /// keeps firewalls letting the host's datagrams back in) and plays what comes back.
    /// If UDP is blocked, nothing arrives and the mouse simply goes over TCP as before.
    /// </summary>
    private async Task FastPathAsync(SecureLink link, CancellationToken ct)
    {
        if (link.RemoteEndPoint is not { } ep) return;
        Socket udp;
        try
        {
            udp = new Socket(ep.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try { udp.IOControl(unchecked((int)0x9800000C) /* SIO_UDP_CONNRESET */, [0, 0, 0, 0], null); } catch { }
            udp.Connect(new IPEndPoint(ep.Address, ep.Port));
        }
        catch (Exception ex)
        {
            Log.Info($"Fast mouse path unavailable ({ex.Message}); the mouse goes over the normal connection only");
            return;
        }
        using (udp)
        {
            link.Send(Protocol.FastHello);
            var receive = Task.Run(async () =>
            {
                var buf = new byte[2048];
                while (!ct.IsCancellationRequested)
                {
                    int n;
                    try { n = await udp.ReceiveAsync(buf, SocketFlags.None, ct); }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException) { await Task.Delay(100, ct); continue; }
                    var m = link.OpenDatagram(buf.AsSpan(0, n));
                    if (m != null && m.Length >= 13 && m[0] == (byte)Msg.MoveTotal) _inputQueue.Add(m);
                }
            }, ct);
            try
            {
                while (!ct.IsCancellationRequested && !link.Completion.IsCompleted)
                {
                    try { udp.Send(link.SealDatagram(Protocol.FastPunch)); }
                    catch (SocketException) { }
                    await Task.Delay(1000, ct);
                }
            }
            finally
            {
                try { udp.Close(); } catch { }
                try { await receive; } catch (OperationCanceledException) { }
            }
        }
    }

    private async Task<List<(IPEndPoint, string)>> FindTargetsAsync(CancellationToken ct)
    {
        if (_address.Length == 0) return await Discovery.FindHostsAsync(ct);

        string hostPart = _address;
        int port = Protocol.TcpPort;
        int colon = _address.LastIndexOf(':');
        if (colon > 0 && _address.IndexOf(':') == colon && int.TryParse(_address[(colon + 1)..], out int p))
        {
            hostPart = _address[..colon];
            port = p;
        }

        var list = new List<(IPEndPoint, string)>();
        try
        {
            IPAddress[] addrs = IPAddress.TryParse(hostPart, out var ip) ? new[] { ip } : await Dns.GetHostAddressesAsync(hostPart, ct);
            foreach (var a in addrs.Where(a => a.AddressFamily == AddressFamily.InterNetwork))
                list.Add((new IPEndPoint(a, port), hostPart));
        }
        catch (SocketException)
        {
        }
        return list;
    }

    private async Task<SecureLink> ConnectAsync(IPEndPoint ep, TimeSpan timeoutAfter, CancellationToken ct)
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutAfter);
            await tcp.ConnectAsync(ep, timeout.Token);
            return await SecureLink.EstablishAsync(tcp, _code, isHost: false, timeout.Token);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private readonly System.Collections.Concurrent.BlockingCollection<byte[]> _inputQueue = new();
    private Thread? _inputThread;

    /// <summary>
    /// Plays received input on its own thread, never on the network thread: replies to the
    /// other PC's "are you there?" checks then never wait behind slow input (on work PCs,
    /// security software can make it slow), and moves that pile up are added into one.
    /// </summary>
    private void InputLoop()
    {
        foreach (var first in _inputQueue.GetConsumingEnumerable())
        {
            try
            {
                var m = first;
                if (m[0] == (byte)Msg.MoveTotal && m.Length >= 13)
                {
                    // Totals (from TCP and UDP, mixed): only the newest one in a row matters.
                    byte[]? after = null;
                    while (_inputQueue.TryTake(out var next))
                    {
                        if (next[0] != (byte)Msg.MoveTotal || next.Length < 13) { after = next; break; }
                        if (InputInjector.IsNewer(next, m)) m = next;
                    }
                    _injector.Handle(m);
                    if (after != null) _injector.Handle(after);
                }
                else if (m[0] == (byte)Msg.Move && m.Length >= 5)
                {
                    int dx = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(m.AsSpan(1));
                    int dy = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(m.AsSpan(3));
                    byte[]? after = null;
                    while (_inputQueue.TryTake(out var next))
                    {
                        if (next[0] != (byte)Msg.Move || next.Length < 5) { after = next; break; }
                        dx += System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(next.AsSpan(1));
                        dy += System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(next.AsSpan(3));
                    }
                    _injector.Handle(Protocol.Move(dx, dy));
                    if (after != null) _injector.Handle(after);
                }
                else _injector.Handle(m);
            }
            catch (Exception ex)
            {
                Log.Error("Playing input", ex);
            }
        }
    }

    /// <summary>The sharing PC can't see the monitor (it's showing this PC), so it asks this PC to switch it.</summary>
    private static void SwitchMonitorFor(string asker, byte[] m)
    {
        int input = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(1));
        string name = System.Text.Encoding.UTF8.GetString(m, 3, m.Length - 3);
        _ = Monitors.Run(() =>
        {
            var monitor = Monitors.Find(name);
            bool ok = monitor != null && Monitors.SetInput(monitor, input);
            Log.Info(monitor == null
                ? $"{asker} asked to switch {name} to {Monitors.InputName(input)}, but this PC doesn't see that monitor"
                : $"{asker} asked to switch {name} to {Monitors.InputName(input)}: {(ok ? "done" : "the monitor didn't respond")}");
            return ok;
        });
    }

    private string? _lastLogged;

    /// <summary>Logs a connection problem once, not on every retry.</summary>
    private void LogOnce(string message)
    {
        if (message == _lastLogged) return;
        _lastLogged = message;
        Log.Info(message);
    }

    private static string Short(Exception ex) => ex switch
    {
        OperationCanceledException => "timed out",
        SocketException se when se.SocketErrorCode == SocketError.ConnectionRefused => "connection refused",
        _ => ex.Message,
    };

    public void Dispose()
    {
        _cts.Cancel();
        _link?.Close("KeyShare was stopped");
        _injector.ReleaseAll();
    }
}
