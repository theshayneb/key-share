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

    public void Start() => _ = Task.Run(() => RunAsync(_cts.Token));

    public void Send(byte[] message) => _link?.Send(message);
    public void SendBulk(byte[] message) => _link?.SendBulk(message);

    /// <summary>Drops the link and reconnects right away (used after waking from sleep).</summary>
    public void Reconnect() => _link?.Close("woke from sleep");

    /// <summary>Connected: the other PC's name and KeyShare version ("" if too old to say).</summary>
    public event Action<string, string>? Connected;

    private async Task RunAsync(CancellationToken ct)
    {
        bool everConnected = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Go straight back to the address that worked last time. It's
                // quicker than searching the network, and works even where the
                // search doesn't (some VPNs and routers block it).
                bool done = false;
                if (_address.Length == 0 && _lastGood is { } last)
                {
                    var r = await SessionAsync(last.ep, last.name, TimeSpan.FromSeconds(3), ct);
                    if (r == Outcome.Connected) { everConnected = true; done = true; }
                }

                if (!done)
                {
                    var targets = await FindTargetsAsync(ct);
                    if (targets.Count == 0)
                    {
                        Status?.Invoke(_address.Length > 0
                            ? $"Can't find {_address}. Retrying…"
                            : "Looking for the host… (is it sharing, and on the same network?)");
                    }
                    foreach (var (ep, name) in targets)
                    {
                        if (_lastGood is { } lg && lg.ep.Equals(ep)) continue; // just tried it
                        if (await SessionAsync(ep, name, TimeSpan.FromSeconds(5), ct) == Outcome.Connected)
                        {
                            everConnected = true;
                            break;
                        }
                    }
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

    private enum Outcome { CouldNotConnect, Connected }

    /// <summary>Connects to one host and runs the session until it ends.</summary>
    private async Task<Outcome> SessionAsync(IPEndPoint ep, string name, TimeSpan timeout, CancellationToken ct)
    {
        Status?.Invoke($"Connecting to {name}…");
        SecureLink link;
        try
        {
            link = await ConnectAsync(ep, timeout, ct);
        }
        catch (WrongCodeException ex)
        {
            Status?.Invoke($"{name}: {ex.Message} Check the code.");
            LogOnce($"Connect to {name} ({ep}): {ex.Message}");
            return Outcome.CouldNotConnect;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogOnce($"Connect to {name} ({ep}) failed: {ex.Message}");
            Status?.Invoke($"Couldn't connect to {name}: {Short(ex)}");
            return Outcome.CouldNotConnect;
        }

        _lastLogged = null;
        _lastGood = (ep, link.PeerName);
        HostRemembered?.Invoke($"{ep}|{link.PeerName}");
        Status?.Invoke($"Connected to {link.PeerName}");
        Log.Info($"Connected to {link.PeerName} ({link.PeerAddress}, KeyShare {(link.PeerVersion.Length > 0 ? link.PeerVersion : "older than 1.1.2")})");
        Connected?.Invoke(link.PeerName, link.PeerVersion);
        link.StallChanged += stalled => Status?.Invoke(stalled
            ? $"The connection to {link.PeerName} is stuck (Wi-Fi or VPN?). Waiting for it…"
            : $"Connected to {link.PeerName}");
        _link = link;
        _injector.RequestReturn = along => link.Send(Protocol.Return(along));
        _injector.RequestOnward = along => link.Send(Protocol.Onward(along));
        link.Start(m =>
        {
            if (m[0] == (byte)Msg.Clip) ClipboardChunk?.Invoke(m);
            else if (m[0] == (byte)Msg.Activity) Power.OtherPcActive();
            else if (m[0] == (byte)Msg.MonitorInput && m.Length >= 3) SwitchMonitorFor(link.PeerName, m);
            else _injector.Handle(m);
        });
        await link.Completion;
        _link = null;
        _injector.ReleaseAll();
        if (!ct.IsCancellationRequested)
        {
            Log.Info($"Disconnected from {link.PeerName} after {link.Uptime}: {link.CloseReason}");
            Status?.Invoke($"Lost connection to {link.PeerName}. Reconnecting…");
        }
        return Outcome.Connected;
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
