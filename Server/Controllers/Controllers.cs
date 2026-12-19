using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Net.Http.Headers;
using PeripheralMonitor.Server.Hubs;
using PeripheralMonitor.Server.Services;
using PeripheralMonitor.Server.Data;
using PeripheralMonitor.Shared.Models;
using System.Text;
using System.Text.Json;
using System.Net.Http.Json;

namespace PeripheralMonitor.Server.Controllers;

// Internal API — protected by X-Internal-Key middleware (only callable by pm_web).
// The Web tier authenticates the user via cookie, then forwards identity on every call via headers:
//   X-Actor          = username
//   X-Actor-Role     = SuperAdmin | InstitutionAdmin | Viewer
//   X-Institution-Id = the caller's institution (empty for SuperAdmin)

public readonly record struct CallerCtx(string Actor, string Role, Guid? InstitutionId, string? Ip)
{
    public bool  IsSuperAdmin  => Role == "SuperAdmin";
    public bool  HasValidScope => IsSuperAdmin || InstitutionId.HasValue;
    public Guid? Scope         => IsSuperAdmin ? null : InstitutionId;
}

public abstract class ScopedController : ControllerBase
{
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    protected CallerCtx Caller()
    {
        var actor = Request.Headers["X-Actor"].FirstOrDefault() ?? "unknown";
        var role  = Request.Headers["X-Actor-Role"].FirstOrDefault() ?? "Viewer";
        Guid? inst = Guid.TryParse(Request.Headers["X-Institution-Id"].FirstOrDefault(), out var g) ? g : null;
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        return new CallerCtx(actor, role, inst, ip);
    }

    /// <summary>
    /// Fail-closed scope guard: rejects any non-SuperAdmin caller with no InstitutionId
    /// so a missing/null InstitutionId can never be interpreted as global SuperAdmin scope.
    /// </summary>
    protected bool TryGetCaller(out CallerCtx caller, out IActionResult? failure)
    {
        caller = Caller();
        if (!caller.HasValidScope)
        {
            failure = StatusCode(StatusCodes.Status403Forbidden, new { error = "Missing institution scope." });
            return false;
        }
        failure = null;
        return true;
    }

    protected static bool IsSafeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (fileName is "." or "..") return false;
        if (fileName.Length > 255) return false;
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(':') || fileName.Contains(".."))
            return false;
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (fileName.Any(char.IsControl)) return false;
        if (Path.GetFileName(fileName) != fileName) return false;
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        if (ReservedWindowsNames.Contains(fileName) || ReservedWindowsNames.Contains(baseName))
            return false;
        return true;
    }
}

// ── Agents ──────────────────────────────────────────────────────────────
[ApiController, Route("api/agents"), AllowAnonymous]
public class AgentsController : ScopedController
{
    private readonly AgentService _svc;
    private readonly AuditService _audit;
    private readonly AgentConnectionRegistry _connections;
    private readonly TunnelManager _tunnels;
    private readonly IHubContext<MonitorHub> _hub;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpFactory;
    private readonly MetricsService _metrics;
    private readonly FeatureService _features;
    private readonly ILogger<AgentsController> _log;

    public AgentsController(AgentService svc, AuditService audit, AgentConnectionRegistry connections, TunnelManager tunnels, IHubContext<MonitorHub> hub, IConfiguration config, IHttpClientFactory httpFactory, MetricsService metrics, FeatureService features, ILogger<AgentsController> log)
    { _svc = svc; _audit = audit; _connections = connections; _tunnels = tunnels; _hub = hub; _config = config; _httpFactory = httpFactory; _metrics = metrics; _features = features; _log = log; }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        return Ok(await _svc.GetAgentsAsync(c.Scope));
    }

    /// <summary>Distinct subgroup names in scope, for assignment suggestions.</summary>
    [HttpGet("subgroups")]
    public async Task<IActionResult> GetSubgroups()
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        return Ok(await _svc.GetSubgroupsAsync(c.Scope));
    }

    /// <summary>Assign or clear a device's subgroup (SuperAdmin any; InstitutionAdmin own).</summary>
    [HttpPut("{id:guid}/subgroup")]
    public async Task<IActionResult> SetSubgroup(Guid id, [FromBody] SetSubgroupRequest req)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        var (ok, error, applied) = await _svc.SetSubgroupAsync(id, req.Subgroup, c.Scope);
        if (!ok) return BadRequest(new { error });
        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.subgroup",
            id.ToString(), applied ?? "(cleared)", c.Ip);
        return Ok(new { subgroup = applied });
    }

    /// <summary>Bulk-move every device in one subgroup to another (or clear it).</summary>
    [HttpPost("subgroups/move")]
    public async Task<IActionResult> MoveSubgroup([FromBody] MoveSubgroupRequest req)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        var (ok, error, moved, applied) = await _svc.MoveSubgroupAsync(
            req.InstitutionId, req.FromSubgroup, req.ToSubgroup, c.Scope);
        if (!ok) return BadRequest(new { error });
        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.subgroup.move",
            $"{req.FromSubgroup ?? "Ungrouped"}→{applied ?? "Ungrouped"}", $"{moved} device(s)", c.Ip);
        return Ok(new { moved, subgroup = applied });
    }

    /// <summary>Live utilisation metrics + sparkline history for all in-scope agents.</summary>
    [HttpGet("metrics")]
    public async Task<IActionResult> GetMetrics()
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        var agents = await _svc.GetAgentsAsync(c.Scope);
        var result = agents.Where(a => a.Status == "Approved").Select(a =>
        {
            var (cpu, ram, disk, ramUsedMb, diskActive, netKbps, cpuHist, ramHist, diskHist, netHist) = _metrics.Get(a.Id);
            return new AgentMetricsDto
            {
                AgentId = a.Id, MachineName = a.MachineName, Platform = a.Platform,
                InstitutionId = a.InstitutionId,
                InstitutionName = a.Institution?.Name ?? "Unassigned",
                Online = _connections.IsOnline(a.Id),
                CpuName = a.CpuName, CpuCores = a.CpuCores, RamMb = a.RamMb,
                DiskInfo = a.DiskInfo, LoggedInUser = a.LoggedInUser, Subgroup = a.Subgroup,
                CpuPercent = cpu, RamPercent = ram, DiskPercent = disk, RamUsedMb = ramUsedMb,
                DiskActivePercent = diskActive, NetworkKbps = netKbps,
                LastHeartbeat = a.LastHeartbeat,
                CpuHistory = cpuHist, RamHistory = ramHist, DiskHistory = diskHist, NetHistory = netHist
            };
        }).ToList();
        return Ok(result);
    }

    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        var (ok, token) = await _svc.ApproveAsync(id, c.Actor, c.Scope);
        if (ok) await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.approve", id.ToString(), null, c.Ip);
        return ok ? Ok(new { token }) : NotFound();
    }

    [HttpPost("{id:guid}/reject")]
    public async Task<IActionResult> Reject(Guid id)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        var ok = await _svc.RejectAsync(id, c.Scope);
        if (ok) await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.reject", id.ToString(), null, c.Ip);
        return ok ? Ok() : NotFound();
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        var ok = await _svc.DeleteAsync(id, c.Scope);
        if (ok) await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.delete", id.ToString(), null, c.Ip);
        return ok ? Ok() : NotFound();
    }

    /// <summary>
    /// Send a remote command (restart / shutdown / cancel-shutdown) to an online agent.
    /// Only SuperAdmin or the agent's own institution admins may issue commands.
    /// Viewers are forbidden (read-only role).
    /// </summary>
    [HttpPost("{id:guid}/command")]
    public async Task<IActionResult> SendCommand(Guid id, [FromBody] SendCommandRequest req)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();

        var agent = await _svc.GetAgentByIdAsync(id, c.Scope);
        if (agent == null) return NotFound(new { error = "Agent not found or out of scope" });

        if (!await _features.IsEnabledAsync(FeatureCatalog.PowerControl, id))
            return BadRequest(new { error = "The Restart/Shutdown feature is disabled for this device." });

        var connectionId = _connections.GetConnectionId(id);
        if (connectionId == null)
            return BadRequest(new { error = "Agent is offline — cannot send command" });

        if (!Enum.TryParse<AgentCommandType>(req.Type, ignoreCase: true, out var cmdType))
            return BadRequest(new { error = $"Unknown command type '{req.Type}'" });

        int? delay = req.DelaySeconds.HasValue ? Math.Clamp(req.DelaySeconds.Value, 0, 86400) : null;

        var commandId = Guid.NewGuid().ToString("N");
        var payload   = new AgentCommandPayload(commandId, cmdType, delay);

        // Fire the command at the agent, then wait briefly for an ack/result.
        var waitTask = _connections.WaitForResult<AgentCommandResult>(commandId, id, TimeSpan.FromSeconds(15),
            () => new AgentCommandResult(commandId, false, "Timed out waiting for agent response"));
        await _hub.Clients.Client(connectionId).SendAsync("ExecuteCommand", payload);
        var result = await waitTask;

        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, $"agent.command.{cmdType.ToString().ToLowerInvariant()}",
            agent.MachineName, result.Success ? "ok" : $"failed: {result.Message}", c.Ip);

        return Ok(new { success = result.Success, message = result.Message });
    }

    /// <summary>List files in the agent's shared folder.</summary>
    [HttpGet("{id:guid}/files")]
    public async Task<IActionResult> ListSharedFiles(Guid id)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        var agent = await _svc.GetAgentByIdAsync(id, c.Scope);
        if (agent == null) return NotFound(new { error = "Agent not found or out of scope" });
        if (!await _features.IsEnabledAsync(FeatureCatalog.FileShare, id))
            return BadRequest(new { error = "The File Share feature is disabled for this device." });

        var connectionId = _connections.GetConnectionId(id);
        if (connectionId == null) return BadRequest(new { error = "Agent is offline" });

        var commandId = Guid.NewGuid().ToString("N");
        var waitTask = _connections.WaitForResult<SharedFolderListing>(commandId, id, TimeSpan.FromSeconds(15),
            () => new SharedFolderListing(commandId, false, "Timed out waiting for agent response", null, null));
        await _hub.Clients.Client(connectionId).SendAsync("ListSharedFolder", commandId);
        var listing = await waitTask;

        if (!listing.Success) return BadRequest(new { error = listing.Message });
        return Ok(new { folderPath = listing.FolderPath, files = listing.Files ?? [] });
    }

    /// <summary>Push a file to the agent's shared folder. Max 50MB, filename only (no paths).</summary>
    [HttpPost("{id:guid}/files/push")]
    [RequestSizeLimit(75L * 1024 * 1024)]
    public async Task<IActionResult> PushFile(Guid id, [FromBody] PushFileRequest req)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();

        var agent = await _svc.GetAgentByIdAsync(id, c.Scope);
        if (agent == null) return NotFound(new { error = "Agent not found or out of scope" });
        if (!await _features.IsEnabledAsync(FeatureCatalog.FileShare, id))
            return BadRequest(new { error = "The File Share feature is disabled for this device." });

        var connectionId = _connections.GetConnectionId(id);
        if (connectionId == null) return BadRequest(new { error = "Agent is offline" });

        if (!IsSafeFileName(req.FileName))
            return BadRequest(new { error = "Invalid file name" });

        // 50 MB raw -> ~67 MB Base64
        const int maxBase64Len = ((50 * 1024 * 1024 + 2) / 3) * 4 + 4;
        if (string.IsNullOrEmpty(req.Base64Content) || req.Base64Content.Length > maxBase64Len)
            return BadRequest(new { error = "File content is empty or exceeds the 50 MB limit." });

        var commandId = Guid.NewGuid().ToString("N");
        var payload   = new FilePushRequest(commandId, req.FileName, req.Base64Content);

        var waitTask = _connections.WaitForResult<AgentCommandResult>(commandId, id, TimeSpan.FromSeconds(60),
            () => new AgentCommandResult(commandId, false, "Timed out waiting for agent response"));
        await _hub.Clients.Client(connectionId).SendAsync("PushFile", payload);
        var result = await waitTask;

        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.file.push",
            $"{agent.MachineName}:{req.FileName}", result.Success ? "ok" : $"failed: {result.Message}", c.Ip);

        return Ok(new { success = result.Success, message = result.Message });
    }

    /// <summary>Pull a file from the agent's shared folder. Filename only (no paths), max 50MB.</summary>
    [HttpGet("{id:guid}/files/pull")]
    public async Task<IActionResult> PullFile(Guid id, [FromQuery] string fileName)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();

        var agent = await _svc.GetAgentByIdAsync(id, c.Scope);
        if (agent == null) return NotFound(new { error = "Agent not found or out of scope" });
        if (!await _features.IsEnabledAsync(FeatureCatalog.FileShare, id))
            return BadRequest(new { error = "The File Share feature is disabled for this device." });

        var connectionId = _connections.GetConnectionId(id);
        if (connectionId == null) return BadRequest(new { error = "Agent is offline" });

        if (!IsSafeFileName(fileName))
            return BadRequest(new { error = "Invalid file name" });

        var commandId = Guid.NewGuid().ToString("N");
        var payload   = new FilePullRequest(commandId, fileName);

        var waitTask = _connections.WaitForResult<FilePullResult>(commandId, id, TimeSpan.FromSeconds(60),
            () => new FilePullResult(commandId, false, "Timed out waiting for agent response", null, null));
        await _hub.Clients.Client(connectionId).SendAsync("PullFile", payload);
        var result = await waitTask;

        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.file.pull",
            $"{agent.MachineName}:{fileName}", result.Success ? "ok" : $"failed: {result.Message}", c.Ip);

        if (!result.Success || string.IsNullOrEmpty(result.Base64Content))
            return BadRequest(new { error = result.Message ?? "Agent returned empty file content" });

        byte[] bytes;
        try { bytes = Convert.FromBase64String(result.Base64Content); }
        catch (FormatException) { return StatusCode(502, new { error = "Agent returned malformed file data." }); }

        return File(bytes, "application/octet-stream", result.FileName ?? fileName);
    }

    /// <summary>Delete a file from the agent's shared folder. Filename only (no paths).</summary>
    [HttpDelete("{id:guid}/files")]
    public async Task<IActionResult> DeleteFile(Guid id, [FromQuery] string fileName)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();

        var agent = await _svc.GetAgentByIdAsync(id, c.Scope);
        if (agent == null) return NotFound(new { error = "Agent not found or out of scope" });
        if (!await _features.IsEnabledAsync(FeatureCatalog.FileShare, id))
            return BadRequest(new { error = "The File Share feature is disabled for this device." });

        var connectionId = _connections.GetConnectionId(id);
        if (connectionId == null) return BadRequest(new { error = "Agent is offline" });

        if (!IsSafeFileName(fileName))
            return BadRequest(new { error = "Invalid file name" });

        var commandId = Guid.NewGuid().ToString("N");
        var payload   = new FileDeleteRequest(commandId, fileName);

        var waitTask = _connections.WaitForResult<FileDeleteResult>(commandId, id, TimeSpan.FromSeconds(30),
            () => new FileDeleteResult(commandId, false, "Timed out waiting for agent response"));
        await _hub.Clients.Client(connectionId).SendAsync("DeleteFile", payload);
        var result = await waitTask;

        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.file.delete",
            $"{agent.MachineName}:{fileName}", result.Success ? "ok" : $"failed: {result.Message}", c.Ip);

        if (!result.Success) return BadRequest(new { error = result.Message });
        return Ok(new { message = result.Message });
    }

    /// <summary>Return the most recent cached Security & Software Audit report for an agent, if any.</summary>
    [HttpGet("{id:guid}/audit")]
    public async Task<IActionResult> GetLatestSystemAudit(Guid id)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        var agent = await _svc.GetAgentByIdAsync(id, c.Scope);
        if (agent == null) return NotFound(new { error = "Agent not found or out of scope" });
        if (!await _features.IsEnabledAsync(FeatureCatalog.SecurityAudit, id))
            return BadRequest(new { error = "The Security & Software Audit feature is disabled for this device." });

        var report = _connections.GetLatestAudit(id);
        return report == null ? NoContent() : Ok(report);
    }

    /// <summary>Trigger a live Security & Software Audit on an online agent (C:\ apps, updates, open ports, desktop hardening).</summary>
    [HttpPost("{id:guid}/audit")]
    public async Task<IActionResult> RunSystemAudit(Guid id)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();

        var agent = await _svc.GetAgentByIdAsync(id, c.Scope);
        if (agent == null) return NotFound(new { error = "Agent not found or out of scope" });
        if (!await _features.IsEnabledAsync(FeatureCatalog.SecurityAudit, id))
            return BadRequest(new { error = "The Security & Software Audit feature is disabled for this device." });

        var connectionId = _connections.GetConnectionId(id);
        if (connectionId == null) return BadRequest(new { error = "Agent is offline" });
        if (!_connections.HasCapability(id, FeatureCatalog.SecurityAudit))
            return BadRequest(new
            {
                error = $"The agent on {agent.MachineName} is running an older version that does not support Security & Software Audit yet. Download and reinstall the latest agent from Workspaces → Download Agent."
            });

        var commandId = Guid.NewGuid().ToString("N");
        var waitTask = _connections.WaitForResult<SystemAuditReport>(commandId, id, TimeSpan.FromSeconds(60),
            () => new SystemAuditReport { CommandId = commandId, Success = false, Message = "Timed out waiting for agent audit response (update check may still be running)." });

        await _hub.Clients.Client(connectionId).SendAsync("RunSystemAudit", commandId);
        var report = await waitTask;

        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.security.audit",
            agent.MachineName, report.Success
                ? $"score={report.SecurityScore}, apps={report.TotalSoftwareCount}, outdated={report.OutdatedSoftwareCount}, riskyPorts={report.RiskyOpenPorts}"
                : $"failed: {report.Message}",
            c.Ip);

        if (!report.Success) return BadRequest(new { error = report.Message ?? "Audit failed" });
        return Ok(report);
    }

    /// <summary>
    /// Generate a Guacamole connection URL for web-based RDP/VNC access to this agent.
    /// Uses Guacamole's guacamole-auth-json extension: we build a signed+encrypted JSON
    /// payload describing the connection, POST it to Guacamole's /api/tokens to get a
    /// real session token, then build the client URL using that token + the connection's
    /// identifier (base64 of "name\0c\0json"). No Guacamole login, no user database.
    ///
    /// Since agent machines are typically behind NAT/firewalls with no inbound access,
    /// this first opens a tunnel through the agent's existing outbound SignalR connection
    /// (see TunnelManager) so Guacamole connects to a local port on THIS server, which
    /// relays bytes to the agent's local RDP/VNC port.
    /// Credentials are stored per institution (set via PUT /api/institutions/{id}/rdp-credentials).
    /// Viewers cannot use this endpoint.
    /// </summary>
    [HttpGet("{id:guid}/remote-desktop")]
    public async Task<IActionResult> GetRemoteDesktopUrl(Guid id)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();

        var agent = await _svc.GetAgentByIdAsync(id, c.Scope);
        if (agent == null) return NotFound(new { error = "Agent not found or out of scope" });
        if (!await _features.IsEnabledAsync(FeatureCatalog.RemoteDesktop, id))
            return BadRequest(new { error = "The Remote Desktop feature is disabled for this device." });

        if (!_connections.IsOnline(id))
            return NotFound(new { error = "Agent is offline — cannot open a remote desktop tunnel." });

        var creds = await _svc.GetRdpCredentialsAsync(agent.InstitutionId);
        if (creds == null)
            return NotFound(new { error = "No RDP credentials configured for this institution. Go to Institutions → Set RDP Credentials." });

        var jsonKey = _config["GuacamoleJsonKey"] ?? "";
        if (string.IsNullOrEmpty(jsonKey))
            return StatusCode(500, new { error = "GUACAMOLE_JSON_KEY is not configured in .env" });

        var protocol = agent.Platform == "Linux" ? "vnc" : "rdp";
        var targetPort = protocol == "rdp" ? 3389 : 5900;

        var localPort = await _tunnels.StartTunnelAsync(id, targetPort, TimeSpan.FromMinutes(15));
        if (localPort == null)
            return StatusCode(503, new { error = "Could not establish a tunnel to the agent. It may have just gone offline." });

        const string connectionName = "session";
        _log.LogInformation("RDP tunnel: host=server:{Port} protocol={Protocol} user={User} domain={Domain}",
            localPort.Value, protocol, creds.Value.Username, creds.Value.Domain ?? "(none)");

        string? authToken;
        try
        {
            var payload = GuacamoleTokenBuilder.BuildEncryptedPayload(
                jsonKey, connectionName, protocol, "server", localPort.Value,
                creds.Value.Username, creds.Value.Password, creds.Value.Domain, TimeSpan.FromMinutes(20));

            var http = _httpFactory.CreateClient();
            using var tokenResp = await http.PostAsync("http://guacamole:8080/guacamole/api/tokens",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["data"] = payload }));

            if (!tokenResp.IsSuccessStatusCode)
            {
                await _tunnels.StopTunnelAsync(id);
                return StatusCode(502, new { error = $"Guacamole rejected the connection token (HTTP {(int)tokenResp.StatusCode})." });
            }

            var tokenJson = await tokenResp.Content.ReadFromJsonAsync<JsonElement>();
            authToken = tokenJson.TryGetProperty("authToken", out var tokProp) ? tokProp.GetString() : null;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Guacamole token exchange failed for agent {Agent}", id);
            await _tunnels.StopTunnelAsync(id);
            return StatusCode(502, new { error = "Failed to negotiate remote desktop session with Guacamole." });
        }

        if (string.IsNullOrEmpty(authToken))
        {
            await _tunnels.StopTunnelAsync(id);
            return StatusCode(502, new { error = "Guacamole did not return an authToken." });
        }

        var idBytes = Encoding.UTF8.GetBytes($"{connectionName}\0c\0json");
        var clientId = Convert.ToBase64String(idBytes);
        var url = $"/remote/#/client/{clientId}?token={authToken}";

        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "agent.remote-desktop.connect", agent.MachineName, protocol, c.Ip);
        return Ok(new { url, protocol });
    }
}
public record PushFileRequest(string FileName, string Base64Content);
public record SendCommandRequest(string Type, int? DelaySeconds);

// ── Events ────────────────────────────────────────────────────────────────
[ApiController, Route("api/events"), AllowAnonymous]
public class EventsController : ScopedController
{
    private readonly AgentService _svc;
    private readonly FeatureService _features;
    public EventsController(AgentService svc, FeatureService features) { _svc = svc; _features = features; }

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int count = 200, [FromQuery] Guid? agentId = null)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        return Ok(await _svc.GetEventsAsync(Math.Clamp(count, 1, 5000), c.Scope, agentId));
    }

    /// <summary>Generate a filtered event report (for the Reports page / print-to-PDF).</summary>
    [HttpPost("report")]
    public async Task<IActionResult> Report([FromBody] ReportRequest req)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();

        // Scope guard: non-superadmins are pinned to their own institution regardless of request.
        Guid? institutionId = c.IsSuperAdmin ? req.InstitutionId : c.InstitutionId;

        if (!c.IsSuperAdmin &&
            !await _features.IsEnabledForInstitutionAsync(FeatureCatalog.Reports, institutionId!.Value))
            return BadRequest(new { error = "The Reports feature is disabled for this institution." });

        var rows = await _svc.GetEventsReportAsync(
            institutionId, req.AgentIds, req.FromUtc, req.ToUtc,
            req.Category, req.EventType, req.Status, req.MachineContains, req.UserContains);

        var result = new ReportResultDto
        {
            Rows = rows.Select(e => new ReportRowDto
            {
                Timestamp = e.Timestamp, MachineName = e.MachineName,
                LoggedInUser = e.Agent?.LoggedInUser, EventType = e.EventType,
                FriendlyName = e.FriendlyName, Category = e.Category, Status = e.Status
            }).ToList(),
            TotalRows = rows.Count,
            Truncated = rows.Count >= 5000
        };
        return Ok(result);
    }
}

// ── Institutions ────────────────────────────────────────────────────────────
[ApiController, Route("api/institutions"), AllowAnonymous]
public class InstitutionsController : ScopedController
{
    private readonly AgentService _svc;
    private readonly AuditService _audit;
    public InstitutionsController(AgentService svc, AuditService audit) { _svc = svc; _audit = audit; }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        var all = await _svc.GetInstitutionsAsync();
        if (!c.IsSuperAdmin)
            all = all.Where(i => i.Id == c.InstitutionId!.Value).ToList();
        return Ok(all);
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateInstRequest r)
    {
        var c = Caller();
        if (!c.IsSuperAdmin) return Forbid();
        if (string.IsNullOrWhiteSpace(r.Name)) return BadRequest(new { error = "Institution name is required" });
        var inst = await _svc.CreateInstitutionAsync(r.Name.Trim(), r.Type, r.ContactEmail);
        await _audit.LogAsync(c.Actor, c.Role, null, "institution.create", inst.Name, null, c.Ip);
        return Ok(inst);
    }

    [HttpGet("{id:guid}/provision-token")]
    public async Task<IActionResult> ProvisionToken(Guid id, [FromQuery] Guid? templateId)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        if (!c.IsSuperAdmin && c.InstitutionId != id) return Forbid();
        var token = await _svc.GenerateProvisionTokenAsync(id, templateId);
        if (token == null) return NotFound(new { error = "Institution not found" });
        return Ok(new { token });
    }

    /// <summary>
    /// Set or update RDP credentials for an institution (used by Guacamole for web-based remote desktop).
    /// SuperAdmin can set credentials for any institution; InstitutionAdmin only for their own.
    /// Credentials are stored AES-256-GCM encrypted using GUACAMOLE_SECRET as the key.
    /// </summary>
    [HttpPut("{id:guid}/rdp-credentials")]
    public async Task<IActionResult> SetRdpCredentials(Guid id, [FromBody] SetRdpCredentialsRequest req)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        if (!c.IsSuperAdmin && c.InstitutionId != id) return Forbid();

        var ok = await _svc.SetRdpCredentialsAsync(id, req.Username, req.Password, req.Domain, c.Scope);
        if (!ok) return NotFound(new { error = "Institution not found" });

        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "institution.rdp-credentials.set",
            id.ToString(), $"username={req.Username}", c.Ip);
        return Ok(new { message = "RDP credentials saved" });
    }

    /// <summary>Check whether RDP credentials are configured (returns username only, never the password).</summary>
    [HttpGet("{id:guid}/rdp-credentials")]
    public async Task<IActionResult> GetRdpCredentials(Guid id)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        if (!c.IsSuperAdmin && c.InstitutionId != id) return Forbid();

        var creds = await _svc.GetRdpCredentialsAsync(id);
        if (creds == null) return Ok(new { configured = false });
        return Ok(new { configured = true, username = creds.Value.Username, domain = creds.Value.Domain });
    }
}
public record CreateInstRequest(string Name, string Type, string ContactEmail);

// ── Users ───────────────────────────────────────────────────────────────────
[ApiController, Route("api/users"), AllowAnonymous]
public class UsersController : ScopedController
{
    private readonly UserService  _users;
    private readonly AuditService _audit;
    public UsersController(UserService users, AuditService audit) { _users = users; _audit = audit; }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        return Ok(await _users.GetUsersAsync(c.Scope));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateUserRequest req)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role != "SuperAdmin" && c.Role != "InstitutionAdmin") return Forbid();
        var (ok, error) = await _users.CreateUserAsync(req, c.Role, c.InstitutionId);
        if (!ok) return BadRequest(new { error });
        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "user.create", req.UserName, $"role={req.Role}", c.Ip);
        return Ok();
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] UpdateUserRequest req)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role != "SuperAdmin" && c.Role != "InstitutionAdmin") return Forbid();
        var (ok, error) = await _users.UpdateUserAsync(id, req.Email, req.Password, c.Role, c.InstitutionId);
        if (!ok) return BadRequest(new { error });
        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "user.update", id,
            req.Password != null ? "password+email" : "email", c.Ip);
        return Ok();
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role != "SuperAdmin" && c.Role != "InstitutionAdmin") return Forbid();
        var (ok, error) = await _users.DeleteUserAsync(id, c.Role, c.InstitutionId, c.Actor);
        if (!ok) return BadRequest(new { error });
        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "user.delete", id, null, c.Ip);
        return Ok();
    }
}

// ── Feature management ──────────────────────────────────────────────────────
[ApiController, Route("api/features"), AllowAnonymous]
public class FeaturesController : ScopedController
{
    private readonly FeatureService _features;
    private readonly AgentService   _agents;
    private readonly AuditService   _audit;
    private readonly IHubContext<MonitorHub> _hub;
    private readonly AgentConnectionRegistry _connections;
    public FeaturesController(FeatureService features, AgentService agents, AuditService audit,
                              IHubContext<MonitorHub> hub, AgentConnectionRegistry connections)
    { _features = features; _agents = agents; _audit = audit; _hub = hub; _connections = connections; }

    /// <summary>
    /// Resolved feature states for the CALLER's own institution. Any admin may call
    /// this (it's read-only and scoped to themselves) — used to drive nav/menu
    /// visibility of feature-gated pages like Reports. SuperAdmin gets all features
    /// as enabled (they manage everything).
    /// </summary>
    [HttpGet("mine")]
    public async Task<IActionResult> GetMine()
    {
        var c = Caller();
        if (c.Role == "Viewer") return Forbid();

        // SuperAdmin isn't institution-scoped; report every feature as available to them.
        if (c.IsSuperAdmin)
            return Ok(FeatureCatalog.All.Select(f => new FeatureStateDto
            {
                Key = f.Key, Name = f.Name, Description = f.Description, Icon = f.Icon,
                HasConfig = f.HasConfig, DefaultEnabled = f.DefaultEnabled, Effective = true
            }).ToList());

        if (c.InstitutionId == null) return Forbid();
        var states = await _features.GetStatesAsync(c.InstitutionId.Value, null);
        return Ok(states);
    }

    /// <summary>
    /// Feature states for an institution (and optionally a specific agent's overrides).
    /// SuperAdmin must pass institutionId; InstitutionAdmin is locked to their own.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] Guid? institutionId, [FromQuery] Guid? agentId)
    {
        var c = Caller();
        // Feature management is SuperAdmin-only.
        if (!c.IsSuperAdmin) return Forbid();

        Guid instId;
        if (agentId.HasValue)
        {
            var a = await _agents.GetAgentByIdAsync(agentId.Value, null);
            if (a == null) return NotFound(new { error = "Agent not found" });
            instId = a.InstitutionId;
        }
        else if (institutionId.HasValue) instId = institutionId.Value;
        else return BadRequest(new { error = "institutionId required" });

        var states = await _features.GetStatesAsync(instId, agentId);
        return Ok(states);
    }

    /// <summary>Set or clear a feature override at institution or agent scope.</summary>
    [HttpPost]
    public async Task<IActionResult> Set([FromBody] SetFeatureFlagRequest req)
    {
        var c = Caller();
        // Feature management is SuperAdmin-only.
        if (!c.IsSuperAdmin) return Forbid();

        if (req.FeatureKey == FeatureCatalog.AppInstall && !string.IsNullOrWhiteSpace(req.ConfigJson))
        {
            try { _ = JsonSerializer.Deserialize<AppControlPolicy>(req.ConfigJson); }
            catch (JsonException) { return BadRequest(new { error = "Invalid Application Control policy JSON." }); }
        }

        try { await _features.SetAsync(req, c.Actor); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        await _audit.LogAsync(c.Actor, c.Role, c.InstitutionId, "feature.set",
            $"{req.FeatureKey}@{req.Scope}:{req.ScopeId}",
            req.Enabled?.ToString() ?? "cleared", c.Ip);

        // For Application Control, push the resolved policy to affected live agents now
        // so the change takes effect without waiting for a reconnect.
        if (req.FeatureKey == FeatureCatalog.AppInstall)
            await RepushAppControlAsync(req);

        return Ok();
    }

    private async Task RepushAppControlAsync(SetFeatureFlagRequest req)
    {
        List<AgentEntity> agents;
        try
        {
            if (req.Scope == "Agent")
            {
                var a = await _agents.GetAgentByIdAsync(req.ScopeId, null);
                agents = a != null ? new List<AgentEntity> { a } : new();
            }
            else
            {
                agents = await _agents.GetAgentsAsync(req.ScopeId);
            }
        }
        catch { return; }

        foreach (var a in agents)
        {
            try
            {
                var conn = _connections.GetConnectionId(a.Id);
                if (conn == null) continue; // offline; will get it on next connect

                var enabled = await _features.IsEnabledAsync(FeatureCatalog.AppInstall, a.Id);
                AppControlPolicy policy;
                if (enabled)
                {
                    var json = await _features.GetConfigAsync(FeatureCatalog.AppInstall, a.Id);
                    policy = string.IsNullOrWhiteSpace(json)
                        ? new AppControlPolicy { Enabled = true }
                        : JsonSerializer.Deserialize<AppControlPolicy>(json) ?? new AppControlPolicy { Enabled = true };
                    policy.Enabled = true;
                }
                else policy = new AppControlPolicy { Enabled = false };

                await _hub.Clients.Client(conn).SendAsync("ApplyAppControlPolicy", policy);
            }
            catch { /* isolate failure per agent so remaining online agents still receive policy */ }
        }
    }
}

// ── Auth validation (called by Web on login) ────────────────────────────────
[ApiController, Route("api/auth"), AllowAnonymous]
public class AuthValidationController : ScopedController
{
    private readonly UserService  _users;
    private readonly AuditService _audit;
    private readonly DemoService  _demo;
    public AuthValidationController(UserService users, AuditService audit, DemoService demo)
    { _users = users; _audit = audit; _demo = demo; }

    [HttpPost("validate")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Validate([FromBody] ValidateLoginRequest req)
    {
        var result = await _users.ValidateAsync(req.UserName, req.Password);
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();

        // Block logins for demo institutions whose trial has expired.
        if (result.Success && result.InstitutionId.HasValue &&
            await _demo.IsExpiredAsync(result.InstitutionId.Value))
        {
            await _audit.LogAsync(req.UserName, result.Role ?? "?", result.InstitutionId,
                "auth.demo_expired", req.UserName, null, ip);
            // Signal failure with a special marker the Web login page recognises.
            return Ok(new ValidateLoginResponse(false, "DEMO_EXPIRED", null, null, null, null));
        }

        if (result.Success)
            await _audit.LogAsync(result.UserName!, result.Role!, result.InstitutionId, "auth.login", result.UserName!, null, ip);
        else
            await _audit.LogAsync(req.UserName, "?", null, "auth.login_failed", req.UserName, null, ip);
        return Ok(result);
    }
}

// ── Demo (self-service trial) ──────────────────────────────────────────────
[ApiController, Route("api/demo"), AllowAnonymous]
public class DemoController : ControllerBase
{
    private readonly DemoService    _demo;
    private readonly CaptchaService _captcha;
    private readonly AuditService   _audit;
    public DemoController(DemoService demo, CaptchaService captcha, AuditService audit)
    { _demo = demo; _captcha = captcha; _audit = audit; }

    /// <summary>Fetch a fresh CAPTCHA challenge for the demo signup form.</summary>
    [HttpGet("captcha")]
    public IActionResult GetCaptcha()
    {
        var c = _captcha.Generate();
        return Ok(new CaptchaChallengeDto(c.Question, c.Token));
    }

    /// <summary>Create a self-service demo institution + admin.</summary>
    [HttpPost("signup")]
    [EnableRateLimiting("public-form")]
    public async Task<IActionResult> Signup([FromBody] DemoSignupRequest req)
    {
        if (!_captcha.Validate(req.CaptchaToken, req.CaptchaAnswer))
            return BadRequest(new { error = "Incorrect answer to the verification question. Please try again." });

        var (ok, error) = await _demo.CreateDemoAsync(
            req.InstitutionName, req.Username, req.Email, req.Password);
        if (!ok) return BadRequest(new { error });

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        await _audit.LogAsync(req.Username, "InstitutionAdmin", null, "demo.signup", req.InstitutionName, null, ip);
        return Ok(new { message = "Demo created. You can now sign in." });
    }
}

// ── Audit log ────────────────────────────────────────────────────────────────
[ApiController, Route("api/audit"), AllowAnonymous]
public class AuditController : ScopedController
{
    private readonly AuditService _audit;
    public AuditController(AuditService audit) => _audit = audit;

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int count = 500)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        return Ok(await _audit.GetLogsAsync(Math.Clamp(count, 1, 5000), c.Scope));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateAuditRequest req)
    {
        await _audit.LogAsync(req);
        return Ok();
    }
}

// ── Templates ────────────────────────────────────────────────────────────────
[ApiController, Route("api/templates"), AllowAnonymous]
public class AgentTemplatesController : ScopedController
{
    private readonly AgentService _svc;
    public AgentTemplatesController(AgentService svc) => _svc = svc;

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        if (!TryGetCaller(out _, out var err)) return err!;
        return Ok(await _svc.GetTemplatesAsync());
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateTplRequest r)
    {
        if (!Caller().IsSuperAdmin) return Forbid();
        return Ok(await _svc.CreateTemplateAsync(r.Name, r.Description));
    }
}
public record CreateTplRequest(string Name, string Description);

// ── Device categories ────────────────────────────────────────────────────────
[ApiController, Route("api/categories"), AllowAnonymous]
public class CategoriesController : ScopedController
{
    private readonly AgentService _svc;
    public CategoriesController(AgentService svc) => _svc = svc;
    [HttpGet] public async Task<IActionResult> GetAll() => Ok(await _svc.GetCategoriesAsync());
}

// ── Contact form (public submit; SuperAdmin-only inbox) ─────────────────────
[ApiController, Route("api/contact"), AllowAnonymous]
public class ContactController : ScopedController
{
    private readonly ContactService _contact;
    private readonly CaptchaService _captcha;
    public ContactController(ContactService contact, CaptchaService captcha)
    { _contact = contact; _captcha = captcha; }

    /// <summary>Public: submit a contact message (CAPTCHA + honeypot protected).</summary>
    [HttpPost]
    [EnableRateLimiting("public-form")]
    public async Task<IActionResult> Submit([FromBody] ContactSubmitRequest req)
    {
        // Honeypot: a real person never sees or fills this field.
        if (!string.IsNullOrWhiteSpace(req.Website))
            return Ok(new { message = "Thanks — your message has been sent." }); // silently drop

        if (!_captcha.Validate(req.CaptchaToken, req.CaptchaAnswer))
            return BadRequest(new { error = "Incorrect answer to the verification question. Please try again." });

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var (ok, error) = await _contact.SubmitAsync(req, ip);
        if (!ok) return BadRequest(new { error });
        return Ok(new { message = "Thanks — your message has been sent." });
    }

    /// <summary>SuperAdmin: all contact messages, newest first.</summary>
    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        if (!Caller().IsSuperAdmin) return Forbid();
        return Ok(await _contact.GetAllAsync());
    }

    /// <summary>SuperAdmin: count of unread messages (drives the nav badge).</summary>
    [HttpGet("unread-count")]
    public async Task<IActionResult> UnreadCount()
    {
        if (!Caller().IsSuperAdmin) return Forbid();
        return Ok(new { count = await _contact.GetUnreadCountAsync() });
    }

    /// <summary>SuperAdmin: mark a message read/unread.</summary>
    [HttpPut("{id:long}/read")]
    public async Task<IActionResult> SetRead(long id, [FromBody] SetReadRequest req)
    {
        if (!Caller().IsSuperAdmin) return Forbid();
        return await _contact.SetReadAsync(id, req.Read)
            ? Ok(new { ok = true })
            : NotFound(new { error = "Message not found" });
    }

    /// <summary>SuperAdmin: delete a message.</summary>
    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id)
    {
        if (!Caller().IsSuperAdmin) return Forbid();
        return await _contact.DeleteAsync(id)
            ? Ok(new { ok = true })
            : NotFound(new { error = "Message not found" });
    }

    public record SetReadRequest(bool Read);
}

// ── Agent package downloads ────────────────────────────────────────────────
[ApiController, Route("api/download"), AllowAnonymous]
public class DownloadController : ScopedController
{
    private readonly AgentPackageService _packages;
    private readonly AgentService        _agents;
    private readonly IConfiguration      _config;
    public DownloadController(AgentPackageService packages, AgentService agents, IConfiguration config)
    { _packages = packages; _agents = agents; _config = config; }

    [HttpGet("{institutionId:guid}/{platform}")]
    public async Task<IActionResult> DownloadAgent(Guid institutionId, string platform)
    {
        if (!TryGetCaller(out var c, out var err)) return err!;
        if (c.Role == "Viewer") return Forbid();
        if (!c.IsSuperAdmin && c.InstitutionId != institutionId) return Forbid();

        platform = platform.ToLowerInvariant();
        if (platform != "windows" && platform != "linux")
            return BadRequest(new { error = "Platform must be 'windows' or 'linux'" });

        var inst = await _agents.GetInstitutionAsync(institutionId);
        if (inst == null) return NotFound(new { error = "Institution not found" });

        if (!_packages.IsPackageAvailable(platform))
            return NotFound(new { error = $"Agent package for '{platform}' is not built yet." });

        var serverUrl = ResolvePublicUrl();
        var zipBytes  = _packages.BuildPackage(platform, institutionId, serverUrl);
        return File(zipBytes, "application/zip",
            $"peripheral-monitor-agent-{inst.Slug}-{platform}.zip");
    }

    /// <summary>
    /// One-file Windows installer for this institution: double-click, accept UAC, done.
    /// Streams the stock agent exe and appends the institution's config, so each
    /// download is personalised without rebuilding anything.
    /// </summary>
    [HttpGet("{institutionId:guid}/windows-installer")]
    public async Task DownloadWindowsInstaller(Guid institutionId, CancellationToken ct)
    {
        if (!TryGetCaller(out var c, out _) || c.Role == "Viewer" || (!c.IsSuperAdmin && c.InstitutionId != institutionId))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var inst = await _agents.GetInstitutionAsync(institutionId);
        if (inst == null) { Response.StatusCode = StatusCodes.Status404NotFound; return; }
        if (!_packages.IsWindowsInstallerAvailable())
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            await Response.WriteAsJsonAsync(new { error = "The Windows agent is not built yet." }, ct);
            return;
        }

        var serverUrl = ResolvePublicUrl();
        var (exePath, trailer) = _packages.GetWindowsInstaller(institutionId, serverUrl);

        await using var exe = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                                             bufferSize: 81920, useAsync: true);
        Response.ContentType   = "application/vnd.microsoft.portable-executable";
        Response.ContentLength = exe.Length + trailer.Length;
        SetAttachmentHeader($"PeripheralMonitorAgent-Setup-{inst.Slug}.exe");
        Response.Headers.CacheControl = "no-store"; // contains an enrolment token
        await exe.CopyToAsync(Response.Body, ct);
        await Response.Body.WriteAsync(trailer, ct);
    }

    /// <summary>
    /// One-file Linux installer for this institution: <c>sudo sh &lt;file&gt;.run</c>.
    /// A shell header followed by a .tar.gz, generated and streamed on the fly.
    /// </summary>
    [HttpGet("{institutionId:guid}/linux-installer")]
    public async Task DownloadLinuxInstaller(Guid institutionId, CancellationToken ct)
    {
        if (!TryGetCaller(out var c, out _) || c.Role == "Viewer" || (!c.IsSuperAdmin && c.InstitutionId != institutionId))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var inst = await _agents.GetInstitutionAsync(institutionId);
        if (inst == null) { Response.StatusCode = StatusCodes.Status404NotFound; return; }
        if (!_packages.IsLinuxInstallerAvailable())
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            await Response.WriteAsJsonAsync(new { error = "The Linux agent is not built yet." }, ct);
            return;
        }

        var serverUrl = ResolvePublicUrl();
        Response.ContentType = "application/octet-stream";
        SetAttachmentHeader($"PeripheralMonitorAgent-Setup-{inst.Slug}.run");
        Response.Headers.CacheControl = "no-store"; // contains an enrolment token
        await _packages.WriteLinuxInstallerAsync(Response.Body, institutionId, serverUrl, ct);
    }

    private string ResolvePublicUrl()
    {
        var configured = _config["PublicUrl"];
        if (!string.IsNullOrWhiteSpace(configured)) return configured.TrimEnd('/');
        return $"{Request.Scheme}://{Request.Host}".TrimEnd('/');
    }

    private void SetAttachmentHeader(string fileName)
    {
        var cd = new ContentDispositionHeaderValue("attachment");
        cd.SetHttpFileName(fileName);
        Response.Headers.ContentDisposition = cd.ToString();
    }

    [HttpGet("platforms")]
    public IActionResult GetPlatforms() => Ok(new
    {
        windows          = _packages.IsPackageAvailable("windows"),
        windowsInstaller = _packages.IsWindowsInstallerAvailable(),
        linux            = _packages.IsPackageAvailable("linux"),
        linuxInstaller   = _packages.IsLinuxInstallerAvailable()
    });

}
