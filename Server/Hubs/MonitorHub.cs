using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using PeripheralMonitor.Server.Services;
using PeripheralMonitor.Shared.Models;
using PeripheralMonitor.Shared.Security;

namespace PeripheralMonitor.Server.Hubs;

[Authorize(AuthenticationSchemes = $"{JwtBearerDefaults.AuthenticationScheme},{InternalKeyAuthenticationHandler.SchemeName}")]
public class MonitorHub : Hub
{
    private readonly AgentService _agents;
    private readonly AgentConnectionRegistry _connections;
    private readonly TunnelManager _tunnels;
    private readonly MetricsService _metrics;
    private readonly FeatureService _features;
    private readonly ILogger<MonitorHub> _log;

    public MonitorHub(AgentService agents, AgentConnectionRegistry connections, TunnelManager tunnels, MetricsService metrics, FeatureService features, ILogger<MonitorHub> log)
    { _agents = agents; _connections = connections; _tunnels = tunnels; _metrics = metrics; _features = features; _log = log; }

    private bool IsInternalDashboard =>
        Context.User?.FindFirst("auth_kind")?.Value == "internal";

    private Guid? GetAuthenticatedAgentInstitutionId() =>
        IsInternalDashboard || Context.User == null ? null : JwtHelper.GetInstitutionId(Context.User);

    public async Task AgentHeartbeat(HeartbeatPayload p)
    {
        var tokenInstId = GetAuthenticatedAgentInstitutionId();
        if (!tokenInstId.HasValue)
            throw new HubException("Unauthorized: valid agent JWT with institution_id claim required.");

        // Always enforce the JWT's institution_id — never trust client-supplied InstitutionId.
        var instId = tokenInstId.Value;
        var sanitized = p with { InstitutionId = instId };

        _log.LogDebug("Heartbeat: {Machine} inst={Inst} devices={N}", sanitized.MachineName, instId, sanitized.DeviceCount);
        var (agentId, userEvent) = await _agents.UpdateHeartbeatAsync(
            sanitized.MachineName, sanitized.MacAddress, sanitized.Platform, instId, sanitized.Timestamp, sanitized.DeviceCount,
            sanitized.LoggedInUser, sanitized.CpuName, sanitized.CpuCores, sanitized.RamMb, sanitized.DiskInfo);

        if (agentId == Guid.Empty)
            return;

        // Detect a new/changed connection for this agent → (re)push its policy once.
        var wasNewConnection = _connections.GetConnectionId(agentId) != Context.ConnectionId;
        _connections.Register(agentId, Context.ConnectionId);
        _connections.SetCapabilities(agentId, sanitized.Capabilities);
        _metrics.Record(agentId, sanitized.CpuPercent, sanitized.RamPercent, sanitized.DiskPercent, sanitized.RamUsedMb,
                        sanitized.DiskActivePercent, sanitized.NetworkKbps);

        if (wasNewConnection)
            await PushAppControlPolicyAsync(agentId);

        await Clients.Group(InstGroup(instId)).SendAsync("OnAgentHeartbeat", sanitized);
        await Clients.Group("superadmin").SendAsync("OnAgentHeartbeat", sanitized);

        // Broadcast login/logout events to dashboards in real time
        if (userEvent != null)
        {
            await Clients.Group(InstGroup(instId)).SendAsync("OnDeviceChanged", userEvent);
            await Clients.Group("superadmin").SendAsync("OnDeviceChanged", userEvent);
        }
    }

    private async Task PushAppControlPolicyAsync(Guid agentId)
    {
        try
        {
            var enabled = await _features.IsEnabledAsync(FeatureCatalog.AppInstall, agentId);
            AppControlPolicy policy;
            if (enabled)
            {
                var json = await _features.GetConfigAsync(FeatureCatalog.AppInstall, agentId);
                policy = string.IsNullOrWhiteSpace(json)
                    ? new AppControlPolicy { Enabled = true }
                    : (System.Text.Json.JsonSerializer.Deserialize<AppControlPolicy>(json) ?? new AppControlPolicy());
                policy.Enabled = true;
            }
            else
            {
                policy = new AppControlPolicy { Enabled = false };
            }

            var conn = _connections.GetConnectionId(agentId);
            if (conn != null)
                await Clients.Client(conn).SendAsync("ApplyAppControlPolicy", policy);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Failed to push AppControl policy to {Agent}", agentId); }
    }

    public async Task DeviceChanged(DeviceChangedPayload p)
    {
        var tokenInstId = GetAuthenticatedAgentInstitutionId();
        if (!tokenInstId.HasValue)
            throw new HubException("Unauthorized: valid agent JWT required.");

        var instId = tokenInstId.Value;
        var sanitized = p with { InstitutionId = instId };

        _log.LogInformation("[{Event}] {Machine} inst={Inst} — {Name}", sanitized.EventType, sanitized.MachineName, instId, sanitized.FriendlyName);
        await _agents.RecordDeviceEventAsync(sanitized);
        await Clients.Group(InstGroup(instId)).SendAsync("OnDeviceChanged", sanitized);
        await Clients.Group("superadmin").SendAsync("OnDeviceChanged", sanitized);
    }

    /// <summary>Agent reports the outcome of a previously-issued command (restart/shutdown/file push).</summary>
    public Task CommandResult(AgentCommandResult result)
    {
        var agentId = _connections.GetAgentIdForConnection(Context.ConnectionId);
        if (!agentId.HasValue) return Task.CompletedTask;
        _log.LogInformation("Command result {Id} from {Agent}: success={Success} {Msg}", result.CommandId, agentId.Value, result.Success, result.Message);
        _connections.CompleteResult(result.CommandId, agentId.Value, result);
        return Task.CompletedTask;
    }

    /// <summary>Agent reports the content of a requested file (file pull).</summary>
    public Task FilePullResult(FilePullResult result)
    {
        var agentId = _connections.GetAgentIdForConnection(Context.ConnectionId);
        if (!agentId.HasValue) return Task.CompletedTask;
        _log.LogInformation("File pull result {Id} from {Agent}: success={Success} file={File}", result.CommandId, agentId.Value, result.Success, result.FileName);
        _connections.CompleteResult(result.CommandId, agentId.Value, result);
        return Task.CompletedTask;
    }

    /// <summary>Agent reports the result of a file delete.</summary>
    public Task FileDeleteResult(FileDeleteResult result)
    {
        var agentId = _connections.GetAgentIdForConnection(Context.ConnectionId);
        if (!agentId.HasValue) return Task.CompletedTask;
        _log.LogInformation("File delete result {Id} from {Agent}: success={Success} {Msg}", result.CommandId, agentId.Value, result.Success, result.Message);
        _connections.CompleteResult(result.CommandId, agentId.Value, result);
        return Task.CompletedTask;
    }

    /// <summary>Agent reports the contents of its shared folder.</summary>
    public Task SharedFolderListing(SharedFolderListing listing)
    {
        var agentId = _connections.GetAgentIdForConnection(Context.ConnectionId);
        if (!agentId.HasValue) return Task.CompletedTask;
        _log.LogInformation("Folder listing {Id} from {Agent}: success={Success} files={N}", listing.CommandId, agentId.Value, listing.Success, listing.Files?.Count ?? 0);
        _connections.CompleteResult(listing.CommandId, agentId.Value, listing);
        return Task.CompletedTask;
    }

    /// <summary>Agent reports the result of a Security & Software Audit.</summary>
    public Task SystemAuditResult(SystemAuditReport report)
    {
        var agentId = _connections.GetAgentIdForConnection(Context.ConnectionId);
        if (!agentId.HasValue) return Task.CompletedTask;
        _log.LogInformation("System audit {Id} from {Agent}: success={Success} score={Score} apps={Apps} ports={Ports}",
            report.CommandId, agentId.Value, report.Success, report.SecurityScore, report.TotalSoftwareCount, report.OpenPorts.Count);
        if (report.Success)
            _connections.SaveLatestAudit(agentId.Value, report);
        _connections.CompleteResult(report.CommandId, agentId.Value, report);
        return Task.CompletedTask;
    }

    public async Task JoinDashboard(string role, string? institutionId)
    {
        if (!IsInternalDashboard)
            throw new HubException("Unauthorized: JoinDashboard is restricted to internal web dashboard connections.");

        if (role == "SuperAdmin")
            await Groups.AddToGroupAsync(Context.ConnectionId, "superadmin");
        else if (Guid.TryParse(institutionId, out var id))
            await Groups.AddToGroupAsync(Context.ConnectionId, InstGroup(id));
    }

    /// <summary>Agent signals it has connected to its local RDP/VNC port and is ready to relay.</summary>
    public Task TunnelReady(string sessionId)
    {
        var agentId = _connections.GetAgentIdForConnection(Context.ConnectionId);
        if (agentId.HasValue)
        {
            _log.LogDebug("TunnelReady from agent {Agent} session {Session}", agentId.Value, sessionId);
            _tunnels.OnAgentReady(agentId.Value, sessionId);
        }
        return Task.CompletedTask;
    }

    /// <summary>Agent forwards raw bytes from its local RDP/VNC connection back to Guacamole.</summary>
    public async Task TunnelDataFromAgent(string sessionId, byte[] data)
    {
        var agentId = _connections.GetAgentIdForConnection(Context.ConnectionId);
        if (agentId.HasValue)
            await _tunnels.OnAgentDataAsync(agentId.Value, sessionId, data);
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        var agentId = _connections.GetAgentIdForConnection(Context.ConnectionId);
        _connections.Unregister(Context.ConnectionId);

        if (agentId.HasValue)
        {
            var capturedId = agentId.Value;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                if (_connections.GetConnectionId(capturedId) == null)
                {
                    _log.LogInformation("Agent {Agent} still offline after 20s grace — stopping tunnel", capturedId);
                    await _tunnels.StopTunnelAsync(capturedId);
                }
            });
        }

        return base.OnDisconnectedAsync(exception);
    }

    private static string InstGroup(Guid id) => $"inst:{id}";
}
