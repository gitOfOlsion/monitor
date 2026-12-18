using System.Net.Sockets;
using Microsoft.AspNetCore.SignalR.Client;

namespace PeripheralMonitor.Agent.Services;

/// <summary>
/// Agent-side half of the SignalR remote-desktop tunnel.
/// Connects ONLY to allowlisted local remote-desktop ports (RDP 3389 on Windows,
/// VNC 5900 / SSH 22 on Linux) and relays raw bytes over SignalR.
/// One active session at a time; teardown is session-scoped so a finishing old relay
/// never kills a newly started session.
/// </summary>
public class TunnelClient : IDisposable
{
    private readonly ILogger<TunnelClient> _log;
    private readonly object _sync = new();
    private ActiveSession? _current;

    public TunnelClient(ILogger<TunnelClient> log) => _log = log;

    public static bool IsAllowedPort(int port) =>
        OperatingSystem.IsWindows()
            ? port == 3389
            : port is 5900 or 22;

    public async Task StartAsync(HubConnection hub, string sessionId, int targetPort)
    {
        if (!IsAllowedPort(targetPort))
        {
            _log.LogWarning("Tunnel {Session} rejected disallowed local port {Port}", sessionId, targetPort);
            return;
        }

        // Tear down any previous tunnel before starting a new one.
        Stop();

        var cts = new CancellationTokenSource();
        var tcp = new TcpClient();
        NetworkStream stream;
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync("127.0.0.1", targetPort, connectCts.Token);
            stream = tcp.GetStream();
            _log.LogInformation("Tunnel {Session} connected to local port {Port}", sessionId, targetPort);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Tunnel {Session} failed to connect to local port {Port} (is RDP/VNC running?)", sessionId, targetPort);
            tcp.Dispose();
            cts.Dispose();
            return;
        }

        var session = new ActiveSession(sessionId, tcp, stream, cts);
        lock (_sync)
        {
            _current?.Dispose();
            _current = session;
        }

        try
        {
            await hub.SendAsync("TunnelReady", sessionId, cts.Token);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to send TunnelReady for {Session} — aborting tunnel", sessionId);
            Stop(sessionId);
            return;
        }

        _ = RelayLoopAsync(hub, session);
    }

    private async Task RelayLoopAsync(HubConnection hub, ActiveSession session)
    {
        var buffer = new byte[16 * 1024];
        var ct = session.Cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await session.Stream.ReadAsync(buffer, ct);
                if (read == 0) break; // local RDP/VNC closed the connection

                var chunk = buffer[..read];
                try
                {
                    await hub.SendAsync("TunnelDataFromAgent", session.SessionId, chunk, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning("SignalR send failed in tunnel relay, waiting for reconnect... ({Msg})", ex.Message);
                    var waited = 0;
                    while (hub.State != HubConnectionState.Connected && waited < 20_000)
                    {
                        await Task.Delay(500, ct);
                        waited += 500;
                    }
                    if (hub.State != HubConnectionState.Connected)
                    {
                        _log.LogWarning("SignalR did not reconnect within 20s — closing tunnel");
                        break;
                    }
                    try { await hub.SendAsync("TunnelDataFromAgent", session.SessionId, chunk, ct); }
                    catch { break; }
                }
            }
        }
        catch (OperationCanceledException) { /* expected on stop */ }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Tunnel {Session} relay loop ended", session.SessionId);
        }
        finally
        {
            Stop(session.SessionId);
        }
    }

    /// <summary>Called when the server forwards bytes from Guacamole to the local RDP/VNC port.</summary>
    public async Task OnServerDataAsync(string sessionId, byte[] data)
    {
        ActiveSession? session;
        lock (_sync) { session = _current; }
        if (session == null || session.SessionId != sessionId) return;

        try
        {
            await session.WriteLock.WaitAsync(session.Cts.Token);
            try
            {
                await session.Stream.WriteAsync(data, session.Cts.Token);
            }
            finally
            {
                session.WriteLock.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Tunnel {Session} failed writing to local connection", sessionId);
            Stop(sessionId);
        }
    }

    /// <summary>Stop the active tunnel. If <paramref name="expectedSessionId"/> is provided, only stops that session.</summary>
    public void Stop(string? expectedSessionId = null)
    {
        ActiveSession? toDispose = null;
        lock (_sync)
        {
            if (_current == null) return;
            if (expectedSessionId != null && _current.SessionId != expectedSessionId) return;
            toDispose = _current;
            _current = null;
        }
        toDispose.Dispose();
    }

    public void Dispose() => Stop();

    private sealed class ActiveSession : IDisposable
    {
        public string SessionId { get; }
        public TcpClient Tcp { get; }
        public NetworkStream Stream { get; }
        public CancellationTokenSource Cts { get; }
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        private int _disposed;

        public ActiveSession(string sessionId, TcpClient tcp, NetworkStream stream, CancellationTokenSource cts)
        {
            SessionId = sessionId;
            Tcp = tcp;
            Stream = stream;
            Cts = cts;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Cts.Cancel(); } catch { }
            try { Stream.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
            try { WriteLock.Dispose(); } catch { }
            try { Cts.Dispose(); } catch { }
        }
    }
}
