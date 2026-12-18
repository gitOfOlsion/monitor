using Microsoft.EntityFrameworkCore;
using PeripheralMonitor.Server.Data;
using PeripheralMonitor.Shared.Models;
using PeripheralMonitor.Shared.Security;

namespace PeripheralMonitor.Server.Services;

public class AgentService
{
    private readonly IDbContextFactory<AppDbContext> _db;
    private readonly IConfiguration _config;
    private readonly MetricsService _metrics;
    private readonly ILogger<AgentService> _log;

    public AgentService(IDbContextFactory<AppDbContext> db, IConfiguration config, MetricsService metrics, ILogger<AgentService> log)
    { _db = db; _config = config; _metrics = metrics; _log = log; }

    private string JwtSecret => _config["Jwt:Secret"] ?? throw new InvalidOperationException("Jwt:Secret not configured");

    // ── Agents ────────────────────────────────────────────────────────────
    public async Task<List<AgentEntity>> GetAgentsAsync(Guid? institutionId = null)
    {
        await using var db = await _db.CreateDbContextAsync();
        var q = db.Agents.Include(a => a.Institution).Include(a => a.Template).AsQueryable();
        if (institutionId.HasValue) q = q.Where(a => a.InstitutionId == institutionId.Value);
        return await q.OrderByDescending(a => a.LastHeartbeat).ToListAsync();
    }

    public async Task<AgentEntity> UpsertFromDiscoveryAsync(DiscoveryBroadcast b)
    {
        await using var db = await _db.CreateDbContextAsync();
        if (!await db.Institutions.AnyAsync(i => i.Id == b.InstitutionId))
            throw new InvalidOperationException($"Unknown institution {b.InstitutionId}");

        var agent = await db.Agents.FirstOrDefaultAsync(a =>
            a.MacAddress == b.MacAddress && a.InstitutionId == b.InstitutionId);

        if (agent == null)
        {
            agent = new AgentEntity
            {
                InstitutionId = b.InstitutionId, MachineName = b.MachineName,
                IPAddress = b.IPAddress, MacAddress = b.MacAddress,
                Platform = b.Platform.ToString(), Status = "Pending"
            };
            db.Agents.Add(agent);
            _log.LogInformation("New agent: {Machine} ({Mac}) inst={Inst}", b.MachineName, b.MacAddress, b.InstitutionId);
        }
        else
        {
            agent.IPAddress = b.IPAddress;
            // Never overwrite an already-approved agent's platform via unauthenticated UDP discovery.
            if (agent.Status != "Approved" && agent.Platform == "Unknown")
                agent.Platform = b.Platform.ToString();
        }

        await db.SaveChangesAsync();
        return agent;
    }

    public async Task<(bool Ok, string? Token)> ApproveAsync(Guid agentId, string by, Guid? callerInst)
    {
        await using var db = await _db.CreateDbContextAsync();
        var agent = await db.Agents.FindAsync(agentId);
        if (agent == null) return (false, null);
        if (callerInst.HasValue && agent.InstitutionId != callerInst.Value) return (false, null);

        var token = JwtHelper.GenerateAgentToken(agent.MachineName, agent.MacAddress, agent.InstitutionId, JwtSecret);
        agent.Status = "Approved"; agent.ApprovedBy = by; agent.ApprovedAt = DateTime.UtcNow; agent.JwtToken = token;
        await db.SaveChangesAsync();
        return (true, token);
    }

    public async Task<bool> RejectAsync(Guid agentId, Guid? callerInst)
    {
        await using var db = await _db.CreateDbContextAsync();
        var a = await db.Agents.FindAsync(agentId);
        if (a == null || (callerInst.HasValue && a.InstitutionId != callerInst.Value)) return false;
        a.Status = "Rejected"; await db.SaveChangesAsync(); return true;
    }

    public async Task<bool> DeleteAsync(Guid agentId, Guid? callerInst)
    {
        await using var db = await _db.CreateDbContextAsync();
        var a = await db.Agents.FindAsync(agentId);
        if (a == null || a.Status == "Approved") return false;
        if (callerInst.HasValue && a.InstitutionId != callerInst.Value) return false;
        await db.FeatureFlags.Where(f => f.Scope == "Agent" && f.ScopeId == agentId).ExecuteDeleteAsync();
        db.Agents.Remove(a);
        await db.SaveChangesAsync();
        _metrics.Remove(agentId);
        return true;
    }

    /// <summary>Fetch an agent by ID, enforcing institution scope. Returns null if not found or out of scope.</summary>
    public async Task<AgentEntity?> GetAgentByIdAsync(Guid agentId, Guid? callerInst)
    {
        await using var db = await _db.CreateDbContextAsync();
        var a = await db.Agents.FindAsync(agentId);
        if (a == null) return null;
        if (callerInst.HasValue && a.InstitutionId != callerInst.Value) return null;
        return a;
    }

    /// <summary>
    /// Set (or clear) a device's subgroup. To avoid fragmentation ("Lab1" vs "lab1"),
    /// if an equivalent subgroup name already exists in the same institution (case /
    /// whitespace-insensitive), the existing canonical spelling is reused.
    /// </summary>
    public async Task<(bool ok, string? error, string? applied)> SetSubgroupAsync(
        Guid agentId, string? subgroup, Guid? callerInst)
    {
        await using var db = await _db.CreateDbContextAsync();
        var a = await db.Agents.FindAsync(agentId);
        if (a == null) return (false, "Agent not found", null);
        if (callerInst.HasValue && a.InstitutionId != callerInst.Value)
            return (false, "Agent is out of your scope", null);

        var trimmed = subgroup?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            a.Subgroup = null; // clear → Ungrouped
        }
        else
        {
            // Reuse an existing equivalent name within the institution (dedup)
            var existing = await db.Agents
                .Where(x => x.InstitutionId == a.InstitutionId && x.Subgroup != null)
                .Select(x => x.Subgroup!)
                .Distinct()
                .ToListAsync();
            var match = existing.FirstOrDefault(e =>
                string.Equals(e.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
            a.Subgroup = match ?? trimmed;
        }

        await db.SaveChangesAsync();
        return (true, null, a.Subgroup);
    }

    /// <summary>
    /// Bulk-reassign every device in one subgroup to another (or clear it). Scoped to a
    /// single institution. "from" is matched case/whitespace-insensitively; the special
    /// value "Ungrouped" (or null/empty) selects devices with no subgroup. The target is
    /// deduped against existing names so a whole group can be moved or renamed in one shot.
    /// </summary>
    public async Task<(bool ok, string? error, int moved, string? applied)> MoveSubgroupAsync(
        Guid institutionId, string? fromSubgroup, string? toSubgroup, Guid? callerInst)
    {
        // Institution admins may only touch their own institution
        if (callerInst.HasValue && institutionId != callerInst.Value)
            return (false, "Institution is out of your scope", 0, null);

        await using var db = await _db.CreateDbContextAsync();

        var fromTrim = fromSubgroup?.Trim();
        bool fromUngrouped = string.IsNullOrWhiteSpace(fromTrim) ||
                             string.Equals(fromTrim, "Ungrouped", StringComparison.OrdinalIgnoreCase);

        // Select the devices in the source group within this institution
        var agentsInInst = await db.Agents.Where(a => a.InstitutionId == institutionId).ToListAsync();
        var sourceDevices = fromUngrouped
            ? agentsInInst.Where(a => string.IsNullOrWhiteSpace(a.Subgroup)).ToList()
            : agentsInInst.Where(a => a.Subgroup != null &&
                  string.Equals(a.Subgroup.Trim(), fromTrim, StringComparison.OrdinalIgnoreCase)).ToList();

        if (sourceDevices.Count == 0)
            return (false, "No devices found in that group", 0, null);

        // Resolve the target name (clear, or dedup against existing canonical spelling)
        var toTrim = toSubgroup?.Trim();
        string? applied;
        if (string.IsNullOrWhiteSpace(toTrim) ||
            string.Equals(toTrim, "Ungrouped", StringComparison.OrdinalIgnoreCase))
        {
            applied = null; // → Ungrouped
        }
        else
        {
            var existing = agentsInInst
                .Where(a => a.Subgroup != null)
                .Select(a => a.Subgroup!)
                .Distinct()
                .FirstOrDefault(e => string.Equals(e.Trim(), toTrim, StringComparison.OrdinalIgnoreCase));
            applied = existing ?? toTrim;
        }

        foreach (var a in sourceDevices) a.Subgroup = applied;
        await db.SaveChangesAsync();
        return (true, null, sourceDevices.Count, applied);
    }

    /// <summary>Distinct subgroup names in an institution (for suggestions), sorted.</summary>
    public async Task<List<string>> GetSubgroupsAsync(Guid? institutionId)
    {
        await using var db = await _db.CreateDbContextAsync();
        var q = db.Agents.Where(a => a.Subgroup != null && a.Subgroup != "");
        if (institutionId.HasValue) q = q.Where(a => a.InstitutionId == institutionId.Value);
        return await q.Select(a => a.Subgroup!).Distinct().OrderBy(s => s).ToListAsync();
    }

    public async Task<(Guid agentId, DeviceChangedPayload? loginEvent)> UpdateHeartbeatAsync(
        string machineName, string macAddress, string platform, Guid institutionId, DateTime ts, int count,
        string? loggedInUser = null, string? cpuName = null, int? cpuCores = null, long? ramMb = null, string? diskInfo = null)
    {
        await using var db = await _db.CreateDbContextAsync();
        var normalizedMac = string.IsNullOrWhiteSpace(macAddress) ? "unknown" : macAddress.Trim();
        var hasRealMac = !normalizedMac.Equals("unknown", StringComparison.OrdinalIgnoreCase);

        // Look up by (InstitutionId, MacAddress) first when MAC is real so machine renames
        // don't violate the unique (InstitutionId, MacAddress) constraint; fall back to MachineName.
        AgentEntity? a = null;
        if (hasRealMac)
            a = await db.Agents.FirstOrDefaultAsync(x => x.MacAddress == normalizedMac && x.InstitutionId == institutionId);
        a ??= await db.Agents.FirstOrDefaultAsync(x => x.MachineName == machineName && x.InstitutionId == institutionId);

        // Auto-register: agent has a valid institution JWT but no DB record yet
        if (a == null)
        {
            if (!await db.Institutions.AnyAsync(i => i.Id == institutionId))
            {
                _log.LogWarning("Heartbeat from {Machine} references institution {Inst} which does not exist. " +
                    "This agent has a stale token — re-download and reinstall the agent from the current dashboard.",
                    machineName, institutionId);
                return (Guid.Empty, null);
            }

            // If MAC is unknown, generate a stable per-machine fallback so multiple machines without a NIC don't collide on the unique index.
            var storedMac = hasRealMac ? normalizedMac : $"unknown-{machineName}";
            a = new AgentEntity
            {
                InstitutionId = institutionId,
                MachineName   = machineName,
                IPAddress     = "remote",
                MacAddress    = storedMac,
                Platform      = string.IsNullOrWhiteSpace(platform) ? "Unknown" : platform,
                FirstSeen     = DateTime.UtcNow,
                Status        = "Approved",
                ApprovedBy    = "auto-provision",
                ApprovedAt    = DateTime.UtcNow
            };
            db.Agents.Add(a);
            await db.SaveChangesAsync(); // persist before recording any initial login event
            _log.LogInformation("Auto-registered agent: {Machine} ({Mac}) [{Platform}] for institution {Inst}",
                machineName, storedMac, platform, institutionId);
        }

        // Respect admin rejection — never auto-reapprove a rejected agent on heartbeat.
        if (a.Status == "Rejected")
            return (Guid.Empty, null);

        // Keep machine name current if matched by MAC after a rename
        if (!string.IsNullOrWhiteSpace(machineName) && a.MachineName != machineName)
            a.MachineName = machineName;

        // Update platform / MAC if previously unknown
        if (a.Platform == "Unknown" && !string.IsNullOrEmpty(platform) && platform != "Unknown")
            a.Platform = platform;
        if (hasRealMac && (a.MacAddress.Equals("unknown", StringComparison.OrdinalIgnoreCase) || a.MacAddress.StartsWith("unknown-", StringComparison.OrdinalIgnoreCase)))
        {
            var macTaken = await db.Agents.AnyAsync(x => x.InstitutionId == institutionId && x.MacAddress == normalizedMac && x.Id != a.Id);
            if (!macTaken) a.MacAddress = normalizedMac;
        }

        // Detect login/logout events by comparing previous vs current user
        DeviceChangedPayload? userEvent = null;
        var prevUser = a.LoggedInUser;
        if (loggedInUser != prevUser)
        {
            a.LoggedInUser = loggedInUser;
            if (!string.IsNullOrEmpty(loggedInUser) && string.IsNullOrEmpty(prevUser))
            {
                userEvent = new DeviceChangedPayload(machineName, institutionId, "Connected",
                    "user-session", loggedInUser, "UserSession", "Active", ts);
            }
            else if (string.IsNullOrEmpty(loggedInUser) && !string.IsNullOrEmpty(prevUser))
            {
                userEvent = new DeviceChangedPayload(machineName, institutionId, "Disconnected",
                    "user-session", prevUser!, "UserSession", "Ended", ts);
            }
            else if (!string.IsNullOrEmpty(loggedInUser) && !string.IsNullOrEmpty(prevUser))
            {
                userEvent = new DeviceChangedPayload(machineName, institutionId, "Connected",
                    "user-session", loggedInUser, "UserSession", "Switched", ts);
            }
        }

        a.LastHeartbeat = ts;
        a.DeviceCount   = count;
        if (a.Status == "Offline")
            a.Status = "Approved";
        // Update hardware info when provided (collected once on agent startup, non-null after first heartbeat)
        if (!string.IsNullOrEmpty(cpuName))  a.CpuName  = cpuName;
        if (cpuCores.HasValue)               a.CpuCores = cpuCores;
        if (ramMb.HasValue)                  a.RamMb    = ramMb;
        if (!string.IsNullOrEmpty(diskInfo)) a.DiskInfo = diskInfo;
        await db.SaveChangesAsync();

        // Persist the login/logout event after the agent row is guaranteed to exist in DB
        if (userEvent != null)
            await RecordDeviceEventAsync(userEvent);

        return (a.Id, userEvent);
    }

    public async Task RecordDeviceEventAsync(DeviceChangedPayload p)
    {
        await using var db = await _db.CreateDbContextAsync();
        var agent = await db.Agents.FirstOrDefaultAsync(a =>
            a.MachineName == p.MachineName && a.InstitutionId == p.InstitutionId);

        // If agent not found, the heartbeat hasn't arrived yet — skip this event
        // (heartbeat auto-registers, next event will succeed)
        if (agent == null)
        {
            _log.LogWarning("DROPPED event: no agent record found for MachineName={Machine} InstitutionId={Inst} (EventType={Type}, Device={Device}). " +
                "This event will NOT appear in the dashboard. If this keeps happening for a machine that " +
                "clearly has an agent installed, check for MachineName/InstitutionId mismatches between the " +
                "heartbeat and device-change payloads.",
                p.MachineName, p.InstitutionId, p.EventType, p.FriendlyName);
            return;
        }

        // Dedup: if this exact event was already recorded (e.g. agent resent it after
        // a reconnect or reinstall replayed its outbox), skip it silently.
        if (p.EventId != Guid.Empty &&
            await db.DeviceEvents.AnyAsync(e => e.EventId == p.EventId))
        {
            return;
        }

        var cat = await db.DeviceCategories.FirstOrDefaultAsync(c => c.Name == p.Category);
        db.DeviceEvents.Add(new DeviceEventEntity
        {
            EventId = p.EventId == Guid.Empty ? Guid.NewGuid() : p.EventId,
            AgentId = agent.Id, CategoryId = cat?.Id, MachineName = p.MachineName,
            EventType = p.EventType, DeviceId = p.DeviceId, FriendlyName = p.FriendlyName,
            Category = p.Category, Status = p.Status, Timestamp = p.Timestamp
        });
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Unique-index violation from a concurrent duplicate insert — safe to ignore.
        }
    }

    public async Task<List<DeviceEventEntity>> GetEventsAsync(int count = 200, Guid? institutionId = null, Guid? agentId = null)
    {
        await using var db = await _db.CreateDbContextAsync();
        var q = db.DeviceEvents.Include(e => e.Agent).AsQueryable();
        if (institutionId.HasValue) q = q.Where(e => e.Agent.InstitutionId == institutionId.Value);
        if (agentId.HasValue)       q = q.Where(e => e.AgentId == agentId.Value);
        return await q.OrderByDescending(e => e.Timestamp).Take(count).ToListAsync();
    }

    /// <summary>
    /// Rich, filtered query for reporting. All filters are optional and combine with AND.
    /// Returns up to 5000 rows (a report is meant to be a bounded, printable document).
    /// </summary>
    public async Task<List<DeviceEventEntity>> GetEventsReportAsync(
        Guid? institutionId, List<Guid>? agentIds, DateTime? fromUtc, DateTime? toUtc,
        string? category, string? eventType, string? status, string? machineContains, string? userContains)
    {
        await using var db = await _db.CreateDbContextAsync();
        var q = db.DeviceEvents.Include(e => e.Agent).AsQueryable();

        if (institutionId.HasValue) q = q.Where(e => e.Agent.InstitutionId == institutionId.Value);
        if (agentIds is { Count: > 0 }) q = q.Where(e => agentIds.Contains(e.AgentId));
        if (fromUtc.HasValue)
        {
            var from = NormalizeUtc(fromUtc.Value);
            q = q.Where(e => e.Timestamp >= from);
        }
        if (toUtc.HasValue)
        {
            var to = NormalizeUtc(toUtc.Value);
            q = q.Where(e => e.Timestamp <= to);
        }
        if (!string.IsNullOrWhiteSpace(category))  q = q.Where(e => e.Category == category);
        if (!string.IsNullOrWhiteSpace(eventType)) q = q.Where(e => e.EventType == eventType);
        if (!string.IsNullOrWhiteSpace(status))    q = q.Where(e => e.Status == status);
        if (!string.IsNullOrWhiteSpace(machineContains))
            q = q.Where(e => e.MachineName.ToLower().Contains(machineContains.ToLower()));
        // "User" filter matches the agent's currently-recorded logged-in user
        if (!string.IsNullOrWhiteSpace(userContains))
            q = q.Where(e => e.Agent.LoggedInUser != null &&
                             e.Agent.LoggedInUser.ToLower().Contains(userContains.ToLower()));

        return await q.OrderByDescending(e => e.Timestamp).Take(5000).ToListAsync();
    }

    public async Task MarkStaleOfflineAsync(TimeSpan staleness)
    {
        await using var db = await _db.CreateDbContextAsync();
        var cutoff = DateTime.UtcNow - staleness;
        var stale  = await db.Agents.Where(a => a.Status == "Approved" &&
            (a.LastHeartbeat == null || a.LastHeartbeat < cutoff)).ToListAsync();
        foreach (var a in stale) a.Status = "Offline";
        if (stale.Count > 0) await db.SaveChangesAsync();
    }

    // ── Institutions ──────────────────────────────────────────────────────
    public async Task<List<InstitutionEntity>> GetInstitutionsAsync()
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.Institutions.OrderBy(i => i.Name).ToListAsync();
    }

    public async Task<InstitutionEntity?> GetInstitutionAsync(Guid id)
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.Institutions.FirstOrDefaultAsync(i => i.Id == id);
    }

    public async Task<InstitutionEntity> CreateInstitutionAsync(string name, string type, string email)
    {
        await using var db = await _db.CreateDbContextAsync();
        var slug = MakeSlug(name);
        var i = 1; var base_ = slug;
        while (await db.Institutions.AnyAsync(x => x.Slug == slug)) slug = $"{base_}-{i++}";
        var inst = new InstitutionEntity { Name = name, Slug = slug, Type = type, ContactEmail = email };
        db.Institutions.Add(inst); await db.SaveChangesAsync();
        return inst;
    }

    public async Task<string?> GenerateProvisionTokenAsync(Guid institutionId, Guid? templateId)
    {
        await using var db = await _db.CreateDbContextAsync();
        if (!await db.Institutions.AnyAsync(i => i.Id == institutionId))
            return null;
        return JwtHelper.GenerateAgentToken("__PROVISIONED__", "__PENDING__", institutionId, JwtSecret);
    }

    // ── AgentTemplates ────────────────────────────────────────────────────
    public async Task<List<AgentTemplateEntity>> GetTemplatesAsync()
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.AgentTemplates.OrderBy(t => t.Name).ToListAsync();
    }

    public async Task<AgentTemplateEntity> CreateTemplateAsync(string name, string desc)
    {
        await using var db = await _db.CreateDbContextAsync();
        var t = new AgentTemplateEntity { Name = name, Description = desc };
        db.AgentTemplates.Add(t); await db.SaveChangesAsync(); return t;
    }

    // ── Categories ────────────────────────────────────────────────────────
    public async Task<List<DeviceCategoryEntity>> GetCategoriesAsync()
    {
        await using var db = await _db.CreateDbContextAsync();
        return await db.DeviceCategories.OrderBy(c => c.Name).ToListAsync();
    }

    private static DateTime NormalizeUtc(DateTime dt) => dt.Kind switch
    {
        DateTimeKind.Utc   => dt,
        DateTimeKind.Local => dt.ToUniversalTime(),
        _                  => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
    };

    private static string MakeSlug(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "institution";
        var s = System.Text.RegularExpressions.Regex.Replace(
            System.Text.RegularExpressions.Regex.Replace(
                name.ToLowerInvariant().Replace(" ", "-"), @"[^a-z0-9\-]", ""),
            @"-+", "-").Trim('-');
        return s.Length > 0 ? s : "institution";
    }

    // ── RDP Credentials (stored encrypted per institution) ─────────────────
    public async Task<(string Username, string Password, string? Domain)?> GetRdpCredentialsAsync(Guid institutionId)
    {
        await using var db = await _db.CreateDbContextAsync();
        var inst = await db.Institutions.FindAsync(institutionId);
        if (inst == null || string.IsNullOrEmpty(inst.RdpUsername) || string.IsNullOrEmpty(inst.RdpPasswordEncrypted))
            return null;
        var decrypted = CredentialEncryption.Decrypt(inst.RdpPasswordEncrypted);
        return (inst.RdpUsername, decrypted, inst.RdpDomain);
    }

    public async Task<bool> SetRdpCredentialsAsync(Guid institutionId, string username, string password, string? domain, Guid? callerInst)
    {
        await using var db = await _db.CreateDbContextAsync();
        var inst = await db.Institutions.FindAsync(institutionId);
        if (inst == null) return false;
        if (callerInst.HasValue && inst.Id != callerInst.Value) return false;
        inst.RdpUsername          = username;
        inst.RdpPasswordEncrypted = CredentialEncryption.Encrypt(password);
        inst.RdpDomain            = domain;
        await db.SaveChangesAsync();
        return true;
    }
}
