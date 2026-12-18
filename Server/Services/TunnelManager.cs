using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using PeripheralMonitor.Server.Hubs;

namespace PeripheralMonitor.Server.Services;

/// <summary>
/// Bridges Guacamole (on this VPS) to an agent's local RDP/VNC port via SignalR tunnel.
///
/// CRITICAL ORDERING: guacd must NOT connect to the tunnel port until the agent has
/// connected to its local RDP/VNC port and is actively relaying. Early agent bytes
/// (such as VNC's RFB server banner) are buffered in a bounded channel until guacd
/// connects and then written sequentially to the TCP stream.
/// </summary>
public class TunnelManager
{
    private readonly IHubContext<MonitorHub> _hub;
    private readonly AgentConnectionRegistry _connections;
    private readonly ILogger<TunnelManager> _log;

    private readonly ConcurrentDictionary<Guid, TunnelSession> _sessions = new();

    public TunnelManager(IHubContext<MonitorHub> hub, AgentConnectionRegistry connections, ILogger<TunnelManager> log)
    {
        _hub = hub; _connections = connections; _log = log;
    }

    public async Task<int?> StartTunnelAsync(Guid agentId, int targetPort, TimeSpan idleTimeout)
    {
        var connId = _connections.GetConnectionId(agentId);
        if (connId == null) return null;

        await StopTunnelAsync(agentId);

        var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        var localPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new TunnelSession(agentId, sessionId, listener, idleTimeout, readyTcs);
        _sessions[agentId] = session;

        _ = AcceptLoopAsync(session);

        try
        {
            await _hub.Clients.Client(connId).SendAsync("StartTunnel", sessionId, targetPort);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed sending StartTunnel to agent {Agent}", agentId);
            await StopSessionAsync(session);
            return null;
        }

        // Wait up to 15 seconds for the agent to connect to its local port and signal ready.
        var completed = await Task.WhenAny(readyTcs.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        if (completed != readyTcs.Task || !readyTcs.Task.Result)
        {
            _log.LogWarning("Tunnel ready-timeout for agent {Agent} — agent did not connect to local port {Port} within 15s", agentId, targetPort);
            await StopSessionAsync(session);
            return null;
        }

        _log.LogInformation("Tunnel started for agent {Agent} session {Session} -> local port {Port} -> target {TargetPort}",
            agentId, sessionId, localPort, targetPort);
        return localPort;
    }

    /// <summary>Called by the hub when the agent signals its local RDP/VNC connection is live.</summary>
    public void OnAgentReady(Guid agentId, string sessionId)
    {
        if (_sessions.TryGetValue(agentId, out var session) && session.SessionId == sessionId)
        {
            _log.LogInformation("Tunnel agent-ready for {Agent} session {Session}", agentId, sessionId);
            session.ReadyTcs.TrySetResult(true);
        }
    }

    public Task StopTunnelAsync(Guid agentId)
    {
        if (_sessions.TryGetValue(agentId, out var session))
            return StopSessionAsync(session);
        return Task.CompletedTask;
    }

    private Task StopSessionAsync(TunnelSession session)
    {
        // Only remove from dictionary if this exact session is still the active one.
        if (_sessions.TryRemove(new KeyValuePair<Guid, TunnelSession>(session.AgentId, session)))
        {
            session.Dispose();
            var connId = _connections.GetConnectionId(session.AgentId);
            if (connId != null)
                _ = _hub.Clients.Client(connId).SendAsync("StopTunnel", session.SessionId);
            _log.LogInformation("Tunnel stopped for agent {Agent} session {Session}", session.AgentId, session.SessionId);
        }
        else
        {
            session.Dispose();
        }
        return Task.CompletedTask;
    }

    /// <summary>Called by the hub when the agent sends tunnel data (RDP/VNC server -> Guacamole).</summary>
    public async Task OnAgentDataAsync(Guid agentId, string sessionId, byte[] data)
    {
        if (!_sessions.TryGetValue(agentId, out var session) || session.SessionId != sessionId)
            return;

        try
        {
            session.Touch();
            await session.ToGuacChannel.Writer.WriteAsync(data, session.Cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }
        catch
        {
            await StopSessionAsync(session);
        }
    }

    private async Task AcceptLoopAsync(TunnelSession session)
    {
        try
        {
            using var client = await session.Listener.AcceptTcpClientAsync(session.Cts.Token);
            using var stream = client.GetStream();

            // Writer task drains buffered/incoming agent chunks sequentially into guacd.
            var writeTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var chunk in session.ToGuacChannel.Reader.ReadAllAsync(session.Cts.Token))
                    {
                        await stream.WriteAsync(chunk, session.Cts.Token);
                        session.Touch();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Tunnel writer ended for agent {Agent}", session.AgentId);
                    session.Cancel();
                }
            });

            var buffer = new byte[16 * 1024];

            while (!session.Cts.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, session.Cts.Token);
                if (read == 0) break; // Guacamole closed the connection

                session.Touch();
                var chunk = buffer[..read];

                // Send to agent, retrying the SAME chunk if the agent briefly reconnects.
                var sent = false;
                var waitedMs = 0;
                while (!sent && !session.Cts.IsCancellationRequested)
                {
                    var connId = _connections.GetConnectionId(session.AgentId);
                    if (connId != null)
                    {
                        try
                        {
                            await _hub.Clients.Client(connId).SendAsync("TunnelData", session.SessionId, chunk, session.Cts.Token);
                            sent = true;
                            continue;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _log.LogDebug(ex, "TunnelData send failed for agent {Agent}, waiting for reconnect", session.AgentId);
                        }
                    }

                    if (waitedMs >= 20_000)
                    {
                        _log.LogWarning("Agent {Agent} unavailable for 20s during tunnel relay — closing tunnel", session.AgentId);
                        break;
                    }
                    await Task.Delay(500, session.Cts.Token);
                    waitedMs += 500;
                }

                if (!sent) break;
            }

            session.Cancel();
            await writeTask;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Tunnel accept loop ended for agent {Agent}", session.AgentId);
        }
        finally
        {
            await StopSessionAsync(session);
        }
    }

    private sealed class TunnelSession : IDisposable
    {
        public Guid AgentId { get; }
        public string SessionId { get; }
        public TcpListener Listener { get; }
        public TaskCompletionSource<bool> ReadyTcs { get; }
        public CancellationTokenSource Cts { get; } = new();
        public Channel<byte[]> ToGuacChannel { get; } = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(512) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        private DateTime _lastActivity = DateTime.UtcNow;
        private readonly Timer _idleTimer;
        private int _disposed;

        public TunnelSession(Guid agentId, string sessionId, TcpListener listener, TimeSpan idleTimeout, TaskCompletionSource<bool> readyTcs)
        {
            AgentId = agentId;
            SessionId = sessionId;
            Listener = listener;
            ReadyTcs = readyTcs;
            _idleTimer = new Timer(_ =>
            {
                if (DateTime.UtcNow - _lastActivity > idleTimeout)
                    Cancel();
            }, null, idleTimeout, idleTimeout);
        }

        public void Touch() => _lastActivity = DateTime.UtcNow;

        public void Cancel()
        {
            try { if (Volatile.Read(ref _disposed) == 0) Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            ReadyTcs.TrySetResult(false);
            ToGuacChannel.Writer.TryComplete();
            try { _idleTimer.Dispose(); } catch { }
            try { Cts.Cancel(); } catch { }
            try { Listener.Stop(); } catch { }
            try { Cts.Dispose(); } catch { }
        }
    }
}
