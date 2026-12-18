using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;
using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Web.Services;

// Thread-safe client forwarding the logged-in user's identity from Blazor's
// AuthenticationStateProvider plus X-Internal-Key on per-request HttpRequestMessages.
// Never mutates HttpClient.DefaultRequestHeaders.
public class ServerApiClient
{
    private readonly HttpClient                  _http;
    private readonly AuthenticationStateProvider _authState;
    private readonly IHttpContextAccessor        _ctx;
    private readonly string                      _internalKey;

    public ServerApiClient(
        HttpClient http,
        AuthenticationStateProvider authState,
        IHttpContextAccessor ctx,
        IConfiguration config)
    {
        _http        = http;
        _authState   = authState;
        _ctx         = ctx;
        _internalKey = config["InternalApiKey"] ?? "";
    }

    private void AttachInternalHeaders(HttpRequestMessage req)
    {
        if (!string.IsNullOrEmpty(_internalKey))
            req.Headers.TryAddWithoutValidation("X-Internal-Key", _internalKey);

        var ip = _ctx.HttpContext?.Connection.RemoteIpAddress?.ToString();
        if (!string.IsNullOrEmpty(ip))
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
    }

    private async Task<HttpRequestMessage> CreateAuthRequestAsync(HttpMethod method, string url, object? body = null)
    {
        var state = await _authState.GetAuthenticationStateAsync();
        var user  = state.User;
        if (user?.Identity?.IsAuthenticated != true)
            throw new UnauthorizedAccessException("User is not authenticated.");

        var req = new HttpRequestMessage(method, url);
        AttachInternalHeaders(req);
        req.Headers.TryAddWithoutValidation("X-Actor", user.Identity.Name ?? "unknown");
        req.Headers.TryAddWithoutValidation("X-Actor-Role", user.FindFirstValue(ClaimTypes.Role) ?? "Viewer");
        var inst = user.FindFirstValue("institution_id");
        if (!string.IsNullOrEmpty(inst))
            req.Headers.TryAddWithoutValidation("X-Institution-Id", inst);

        if (body != null)
            req.Content = JsonContent.Create(body);
        return req;
    }

    private HttpRequestMessage CreatePublicRequest(HttpMethod method, string url, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        AttachInternalHeaders(req);
        if (body != null)
            req.Content = JsonContent.Create(body);
        return req;
    }

    private async Task<T?> GetAuthJsonAsync<T>(string url)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Get, url);
        using var res = await _http.SendAsync(req);
        res.EnsureSuccessStatusCode();
        return await TryReadJsonAsync<T>(res.Content);
    }

    private static async Task<T?> TryReadJsonAsync<T>(HttpContent content)
    {
        try { return await content.ReadFromJsonAsync<T>(); }
        catch (JsonException) { return default; }
        catch (NotSupportedException) { return default; }
    }

    // ── Agents ────────────────────────────────────────────────────────────
    public Task<List<AgentDto>?> GetAgentsAsync() =>
        GetAuthJsonAsync<List<AgentDto>>("/api/agents");

    public Task<List<AgentMetricsDto>?> GetMetricsAsync() =>
        GetAuthJsonAsync<List<AgentMetricsDto>>("/api/agents/metrics");

    public Task<List<string>?> GetSubgroupsAsync() =>
        GetAuthJsonAsync<List<string>>("/api/agents/subgroups");

    // ── Demo signup (public) ──────────────────────────────────────────────
    public async Task<CaptchaChallengeDto?> GetCaptchaAsync()
    {
        using var req = CreatePublicRequest(HttpMethod.Get, "/api/demo/captcha");
        using var res = await _http.SendAsync(req);
        if (!res.IsSuccessStatusCode) return null;
        return await TryReadJsonAsync<CaptchaChallengeDto>(res.Content);
    }

    public async Task<(bool ok, string? error)> DemoSignupAsync(DemoSignupRequest body)
    {
        using var req = CreatePublicRequest(HttpMethod.Post, "/api/demo/signup", body);
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode) return (true, null);
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (false, err?.Error ?? $"Demo signup failed (HTTP {(int)r.StatusCode}).");
    }

    // ── Contact form ──────────────────────────────────────────────────────
    public async Task<(bool ok, string? error)> ContactSubmitAsync(ContactSubmitRequest body)
    {
        using var req = CreatePublicRequest(HttpMethod.Post, "/api/contact", body);
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode) return (true, null);
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (false, err?.Error ?? "Could not send your message. Please try again.");
    }

    public Task<List<ContactMessageDto>?> GetContactMessagesAsync() =>
        GetAuthJsonAsync<List<ContactMessageDto>>("/api/contact");

    public async Task<int> GetContactUnreadCountAsync()
    {
        try
        {
            var r = await GetAuthJsonAsync<UnreadCountResponse>("/api/contact/unread-count");
            return r?.Count ?? 0;
        }
        catch { return 0; }
    }

    public async Task<bool> SetContactReadAsync(long id, bool read)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Put, $"/api/contact/{id}/read", new { Read = read });
        using var r = await _http.SendAsync(req);
        return r.IsSuccessStatusCode;
    }

    public async Task<bool> DeleteContactMessageAsync(long id)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Delete, $"/api/contact/{id}");
        using var r = await _http.SendAsync(req);
        return r.IsSuccessStatusCode;
    }
    private sealed class UnreadCountResponse { public int Count { get; set; } }

    public async Task<(bool ok, string? error)> SetSubgroupAsync(Guid agentId, string? subgroup)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Put, $"/api/agents/{agentId}/subgroup", new SetSubgroupRequest(subgroup));
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode) return (true, null);
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (false, err?.Error ?? $"Failed to set subgroup (HTTP {(int)r.StatusCode}).");
    }

    public async Task<(bool ok, int moved, string? error)> MoveSubgroupAsync(Guid institutionId, string? from, string? to)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, "/api/agents/subgroups/move",
            new MoveSubgroupRequest(institutionId, from, to));
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode)
        {
            var body = await TryReadJsonAsync<MoveResult>(r.Content);
            return (true, body?.Moved ?? 0, null);
        }
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (false, 0, err?.Error ?? $"Failed to move subgroup (HTTP {(int)r.StatusCode}).");
    }
    private sealed class MoveResult { public int Moved { get; set; } public string? Subgroup { get; set; } }

    public async Task<bool> ApproveAsync(Guid id)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, $"/api/agents/{id}/approve");
        using var r = await _http.SendAsync(req);
        return r.IsSuccessStatusCode;
    }

    public async Task<bool> RejectAsync(Guid id)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, $"/api/agents/{id}/reject");
        using var r = await _http.SendAsync(req);
        return r.IsSuccessStatusCode;
    }

    public async Task<bool> DeleteAsync(Guid id)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Delete, $"/api/agents/{id}");
        using var r = await _http.SendAsync(req);
        return r.IsSuccessStatusCode;
    }

    /// <summary>Send a remote command (Restart, Shutdown, CancelShutdown) to an online agent.</summary>
    public async Task<(bool ok, string? message)> SendCommandAsync(Guid agentId, string type, int? delaySeconds = null)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, $"/api/agents/{agentId}/command", new { type, delaySeconds });
        using var r = await _http.SendAsync(req);
        var body = await TryReadJsonAsync<CommandResponse>(r.Content);
        if (r.IsSuccessStatusCode) return (body?.Success ?? false, body?.Message);
        return (false, body?.Message ?? body?.Error ?? $"Command failed (HTTP {(int)r.StatusCode}).");
    }

    private record CommandResponse(bool Success, string? Message, string? Error);

    // ── Events ────────────────────────────────────────────────────────────
    public Task<List<DeviceEventDto>?> GetEventsAsync(int count = 200, Guid? agentId = null)
    {
        var url = $"/api/events?count={count}";
        if (agentId.HasValue) url += $"&agentId={agentId}";
        return GetAuthJsonAsync<List<DeviceEventDto>>(url);
    }

    // ── Institutions ──────────────────────────────────────────────────────
    public Task<List<InstitutionDto>?> GetInstitutionsAsync() =>
        GetAuthJsonAsync<List<InstitutionDto>>("/api/institutions");

    // ── Reporting ─────────────────────────────────────────────────────────
    public async Task<(ReportResultDto? result, string? error)> GenerateReportAsync(ReportRequest body)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, "/api/events/report", body);
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode)
            return (await TryReadJsonAsync<ReportResultDto>(r.Content), null);
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (null, err?.Error ?? $"Server returned {(int)r.StatusCode}.");
    }

    // ── Feature management ────────────────────────────────────────────────
    public Task<List<FeatureStateDto>?> GetFeaturesAsync(Guid? institutionId = null, Guid? agentId = null)
    {
        var qs = new List<string>();
        if (institutionId.HasValue) qs.Add($"institutionId={institutionId}");
        if (agentId.HasValue)       qs.Add($"agentId={agentId}");
        var url = "/api/features" + (qs.Count > 0 ? "?" + string.Join("&", qs) : "");
        return GetAuthJsonAsync<List<FeatureStateDto>>(url);
    }

    public Task<List<FeatureStateDto>?> GetMyFeaturesAsync() =>
        GetAuthJsonAsync<List<FeatureStateDto>>("/api/features/mine");

    public async Task<(bool ok, string? error)> SetFeatureAsync(SetFeatureFlagRequest body)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, "/api/features", body);
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode) return (true, null);
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (false, err?.Error ?? $"Failed to update feature (HTTP {(int)r.StatusCode}).");
    }

    public async Task<InstitutionDto?> CreateInstitutionAsync(string name, string type, string email)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, "/api/institutions", new { name, type, contactEmail = email });
        using var r = await _http.SendAsync(req);
        return r.IsSuccessStatusCode ? await TryReadJsonAsync<InstitutionDto>(r.Content) : null;
    }

    public async Task<string?> GetProvisionTokenAsync(Guid institutionId, Guid? templateId = null)
    {
        var url = $"/api/institutions/{institutionId}/provision-token";
        if (templateId.HasValue) url += $"?templateId={templateId}";
        var r = await GetAuthJsonAsync<ProvisionResponse>(url);
        return r?.Token;
    }

    // ── Users ─────────────────────────────────────────────────────────────
    public Task<List<UserDto>?> GetUsersAsync() =>
        GetAuthJsonAsync<List<UserDto>>("/api/users");

    public async Task<(bool ok, string? error)> CreateUserAsync(CreateUserRequest body)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, "/api/users", body);
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode) return (true, null);
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (false, err?.Error ?? $"Failed to create user (HTTP {(int)r.StatusCode}).");
    }

    public async Task<(bool ok, string? error)> UpdateUserAsync(string id, UpdateUserRequest body)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Put, $"/api/users/{id}", body);
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode) return (true, null);
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (false, err?.Error ?? $"Failed to update user (HTTP {(int)r.StatusCode}).");
    }

    public async Task<(bool ok, string? error)> DeleteUserAsync(string id)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Delete, $"/api/users/{id}");
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode) return (true, null);
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (false, err?.Error ?? $"Failed to delete user (HTTP {(int)r.StatusCode}).");
    }

    // ── Audit ─────────────────────────────────────────────────────────────
    public Task<List<AuditLogDto>?> GetAuditLogsAsync(int count = 500) =>
        GetAuthJsonAsync<List<AuditLogDto>>($"/api/audit?count={count}");

    // ── PC Security & Software Audit ──────────────────────────────────────
    public async Task<SystemAuditReport?> GetLatestSystemAuditAsync(Guid agentId)
    {
        try
        {
            using var req = await CreateAuthRequestAsync(HttpMethod.Get, $"/api/agents/{agentId}/audit");
            using var r = await _http.SendAsync(req);
            if (r.StatusCode == System.Net.HttpStatusCode.NoContent || !r.IsSuccessStatusCode) return null;
            return await TryReadJsonAsync<SystemAuditReport>(r.Content);
        }
        catch { return null; }
    }

    public async Task<(SystemAuditReport? report, string? error)> RunSystemAuditAsync(Guid agentId)
    {
        try
        {
            using var req = await CreateAuthRequestAsync(HttpMethod.Post, $"/api/agents/{agentId}/audit");
            using var r = await _http.SendAsync(req);
            if (r.IsSuccessStatusCode)
            {
                var report = await TryReadJsonAsync<SystemAuditReport>(r.Content);
                return (report, report == null ? "Invalid audit response from server." : null);
            }
            var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
            return (null, err?.Error ?? $"Audit failed (HTTP {(int)r.StatusCode}).");
        }
        catch (Exception ex)
        {
            return (null, $"Audit request failed: {ex.Message}");
        }
    }

    // ── Templates ─────────────────────────────────────────────────────────
    public Task<List<AgentTemplateDto>?> GetTemplatesAsync() =>
        GetAuthJsonAsync<List<AgentTemplateDto>>("/api/templates");

    public async Task<AgentTemplateDto?> CreateTemplateAsync(string name, string description)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, "/api/templates", new { name, description });
        using var r = await _http.SendAsync(req);
        return r.IsSuccessStatusCode ? await TryReadJsonAsync<AgentTemplateDto>(r.Content) : null;
    }

    // ── Categories ────────────────────────────────────────────────────────
    public Task<List<DeviceCategoryDto>?> GetCategoriesAsync() =>
        GetAuthJsonAsync<List<DeviceCategoryDto>>("/api/categories");

    // ── File share (push/pull to agent's shared folder) ───────────────────
    public async Task<(bool ok, string? folderPath, List<SharedFileDto> files, string? error)> ListSharedFilesAsync(Guid agentId)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Get, $"/api/agents/{agentId}/files");
        using var r = await _http.SendAsync(req);
        if (!r.IsSuccessStatusCode)
        {
            var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
            return (false, null, [], err?.Error ?? $"Failed to list files (HTTP {(int)r.StatusCode}).");
        }
        var body = await TryReadJsonAsync<FileListResponse>(r.Content);
        return (true, body?.FolderPath, body?.Files ?? [], null);
    }

    public async Task<(bool ok, string? message)> PushFileAsync(Guid agentId, string fileName, byte[] content)
    {
        var base64 = Convert.ToBase64String(content);
        using var req = await CreateAuthRequestAsync(HttpMethod.Post, $"/api/agents/{agentId}/files/push",
            new { fileName, base64Content = base64 });
        using var r = await _http.SendAsync(req);
        var body = await TryReadJsonAsync<CommandResponse>(r.Content);
        if (r.IsSuccessStatusCode) return (body?.Success ?? false, body?.Message);
        return (false, body?.Message ?? body?.Error ?? $"Push failed (HTTP {(int)r.StatusCode}).");
    }

    /// <summary>Returns the raw bytes of a file pulled from the agent, or null on failure.</summary>
    public async Task<(byte[]? bytes, string? error)> PullFileAsync(Guid agentId, string fileName)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Get,
            $"/api/agents/{agentId}/files/pull?fileName={Uri.EscapeDataString(fileName)}");
        using var r = await _http.SendAsync(req);
        if (!r.IsSuccessStatusCode)
        {
            var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
            return (null, err?.Error ?? $"Pull failed (HTTP {(int)r.StatusCode}).");
        }
        return (await r.Content.ReadAsByteArrayAsync(), null);
    }

    public async Task<(bool ok, string? error)> DeleteSharedFileAsync(Guid agentId, string fileName)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Delete,
            $"/api/agents/{agentId}/files?fileName={Uri.EscapeDataString(fileName)}");
        using var r = await _http.SendAsync(req);
        if (r.IsSuccessStatusCode) return (true, null);
        var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
        return (false, err?.Error ?? $"Delete failed (HTTP {(int)r.StatusCode}).");
    }

    // ── Remote desktop (Guacamole) ────────────────────────────────────────
    public async Task<(bool ok, string? url, string? protocol, string? error)> GetRemoteDesktopUrlAsync(Guid agentId)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Get, $"/api/agents/{agentId}/remote-desktop");
        using var r = await _http.SendAsync(req);
        if (!r.IsSuccessStatusCode)
        {
            var err = await TryReadJsonAsync<ErrorResponse>(r.Content);
            return (false, null, null, err?.Error ?? $"Remote desktop unavailable (HTTP {(int)r.StatusCode}).");
        }
        var body = await TryReadJsonAsync<RemoteDesktopResponse>(r.Content);
        return (true, body?.Url, body?.Protocol, null);
    }

    public async Task<(bool configured, string? username, string? domain)> GetRdpCredentialStatusAsync(Guid institutionId)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Get, $"/api/institutions/{institutionId}/rdp-credentials");
        using var r = await _http.SendAsync(req);
        if (!r.IsSuccessStatusCode) return (false, null, null);
        var body = await TryReadJsonAsync<RdpCredentialStatusResponse>(r.Content);
        return (body?.Configured ?? false, body?.Username, body?.Domain);
    }

    public async Task<bool> SetRdpCredentialsAsync(Guid institutionId, string username, string password, string? domain)
    {
        using var req = await CreateAuthRequestAsync(HttpMethod.Put, $"/api/institutions/{institutionId}/rdp-credentials",
            new { username, password, domain });
        using var r = await _http.SendAsync(req);
        return r.IsSuccessStatusCode;
    }

    private record RemoteDesktopResponse(string Url, string Protocol);
    private record RdpCredentialStatusResponse(bool Configured, string? Username, string? Domain);
    private record FileListResponse(string? FolderPath, List<SharedFileDto> Files);
    private record ProvisionResponse(string Token);
    private record ErrorResponse(string Error);
}
