using System.Collections.Concurrent;
using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Server.Services;

/// <summary>
/// In-memory registry of live agent SignalR connections.
/// Maps AgentEntity.Id -> Hub ConnectionId, so the server can push commands
/// to a specific agent. Also tracks pending request/response correlation
/// for commands, file pulls, and folder listings (all keyed by CommandId and
/// bound to the target AgentId so another agent cannot spoof results).
/// </summary>
public class AgentConnectionRegistry
{
    private sealed record PendingEntry(Guid ExpectedAgentId, TaskCompletionSource<object> Tcs);

    private readonly ConcurrentDictionary<Guid, string> _agentToConnection = new();
    private readonly ConcurrentDictionary<string, Guid> _connectionToAgent = new();
    private readonly ConcurrentDictionary<string, PendingEntry> _pending = new();
    private readonly ConcurrentDictionary<Guid, SystemAuditReport> _latestAudits = new();
    private readonly ConcurrentDictionary<Guid, HashSet<string>> _capabilities = new();

    public void SaveLatestAudit(Guid agentId, SystemAuditReport report) => _latestAudits[agentId] = report;

    public SystemAuditReport? GetLatestAudit(Guid agentId) =>
        _latestAudits.TryGetValue(agentId, out var r) ? r : null;

    public void SetCapabilities(Guid agentId, IEnumerable<string>? capabilities)
    {
        if (capabilities == null)
        {
            _capabilities.TryRemove(agentId, out _);
            return;
        }
        _capabilities[agentId] = new HashSet<string>(capabilities, StringComparer.OrdinalIgnoreCase);
    }

    public bool HasCapability(Guid agentId, string capability) =>
        _capabilities.TryGetValue(agentId, out var set) && set.Contains(capability);

    public void Register(Guid agentId, string connectionId)
    {
        if (_agentToConnection.TryGetValue(agentId, out var prevConn) && prevConn != connectionId)
            _connectionToAgent.TryRemove(prevConn, out _);

        _agentToConnection[agentId] = connectionId;
        _connectionToAgent[connectionId] = agentId;
    }

    public void Unregister(string connectionId)
    {
        if (_connectionToAgent.TryRemove(connectionId, out var agentId))
        {
            // Only remove the agent->connection entry if it still points to THIS connection.
            // Prevents a delayed disconnect of an old connection from evicting a newer reconnect.
            if (_agentToConnection.TryRemove(new KeyValuePair<Guid, string>(agentId, connectionId)))
                _capabilities.TryRemove(agentId, out _);
        }
    }

    public string? GetConnectionId(Guid agentId) =>
        _agentToConnection.TryGetValue(agentId, out var c) ? c : null;

    public Guid? GetAgentIdForConnection(string connectionId) =>
        _connectionToAgent.TryGetValue(connectionId, out var id) ? id : null;

    public bool IsOnline(Guid agentId) => _agentToConnection.ContainsKey(agentId);

    /// <summary>
    /// Register a pending request bound to <paramref name="expectedAgentId"/> and return a task
    /// that completes when that agent reports a result of type <typeparamref name="T"/>.
    /// </summary>
    public async Task<T> WaitForResult<T>(string commandId, Guid expectedAgentId, TimeSpan timeout, Func<T> onTimeout)
    {
        var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[commandId] = new PendingEntry(expectedAgentId, tcs);

        try
        {
            using var cts = new CancellationTokenSource(timeout);
            var obj = await tcs.Task.WaitAsync(cts.Token);
            return obj is T typed ? typed : onTimeout();
        }
        catch (OperationCanceledException)
        {
            return onTimeout();
        }
        finally
        {
            _pending.TryRemove(commandId, out _);
        }
    }

    /// <summary>Complete a pending command only if reported by the expected agent.</summary>
    public bool CompleteResult(string commandId, Guid reportingAgentId, object result)
    {
        if (_pending.TryGetValue(commandId, out var entry) && entry.ExpectedAgentId == reportingAgentId)
        {
            if (_pending.TryRemove(new KeyValuePair<string, PendingEntry>(commandId, entry)))
            {
                entry.Tcs.TrySetResult(result);
                return true;
            }
        }
        return false;
    }
}
