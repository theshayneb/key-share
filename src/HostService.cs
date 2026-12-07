using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace KeyShare;

/// <summary>
/// Runs on the PC whose keyboard and mouse are shared: listens for the other PC,
/// checks its share code, and keeps one link open at a time.
/// </summary>
internal sealed class HostService : IDisposable
{
    private readonly string _code;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private SecureLink? _current;

    public event Action<string>? Status;
    public event Action<string, string>? Connected;    // peer name, peer KeyShare version ("" if too old to say)
    public event Action? Disconnected;
    public event Action<float>? ReturnRequested;
    public event Action<byte[]>? ClipboardChunk; // raised on a network thread

    public HostService(string code) => _code = code;

    public bool IsConnected => Volatile.Read(ref _current) != null;
    /// <summary>Connected and the link is actually moving (not stuck on a network hiccup).</summary>
    public bool IsUsable => Volatile.Read(ref _current) is { IsStalled: false };
    public event Action<string, bool>? StallChanged; // peer name, stalled

    public void Send(byte[] message) => Volatile.Read(ref _current)?.Send(message);
    public void SendBulk(byte[] message) => Volatile.Read(ref _current)?.SendBulk(message);

    /// <summary>Drops the current link (after waking from sleep, it's probably dead). The other PC reconnects.</summary>
    public void DropLink() => Volatile.Read(ref _current)?.Close("woke from sleep");

    // At most a few handshakes at once, and a failed one keeps its slot for a second:
    // a stray or slow connection can't hold up the real one, and guessing codes stays slow.
    private readonly SemaphoreSlim _handshakes = new(4);

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Any, Protocol.TcpPort);
        _listener.Start();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _ = Task.Run(() => Discovery.RespondAsync(s => Status?.Invoke(s), _cts.Token));
        Status?.Invoke("Waiting for the other PC to join…");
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
        var old = Interlocked.Exchange(ref _current, link);
        old?.Close($"a new connection from {link.PeerAddress} replaced it");
        link.StallChanged += stalled => { if (Volatile.Read(ref _current) == link) StallChanged?.Invoke(link.PeerName, stalled); };
        link.Start(OnMessage);
        Log.Info($"Connected to {link.PeerName} ({link.PeerAddress}, KeyShare {(link.PeerVersion.Length > 0 ? link.PeerVersion : "older than 1.1.2")})");
        Connected?.Invoke(link.PeerName, link.PeerVersion);
        link.Completion.ContinueWith(_ =>
        {
            Log.Info($"Disconnected from {link.PeerName} after {link.Uptime}: {link.CloseReason}");
            if (Interlocked.CompareExchange(ref _current, null, link) == link)
                Disconnected?.Invoke();
        }, TaskScheduler.Default);
    }

    private void OnMessage(byte[] m)
    {
        if (m[0] == (byte)Msg.Return && m.Length >= 5)
            ReturnRequested?.Invoke(BinaryPrimitives.ReadSingleLittleEndian(m.AsSpan(1)));
        else if (m[0] == (byte)Msg.Clip)
            ClipboardChunk?.Invoke(m);
        else if (m[0] == (byte)Msg.Activity)
            Power.OtherPcActive();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        Interlocked.Exchange(ref _current, null)?.Close("KeyShare was stopped");
    }
}
