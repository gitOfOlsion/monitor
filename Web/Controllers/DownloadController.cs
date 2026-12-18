using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace PeripheralMonitor.Web.Controllers;

/// <summary>
/// Authenticated browser download proxy for agent installers.
/// Keeps pm_server's /api/* completely unexposed on Caddy while verifying
/// the user's Cookie session, role, and institution scope before streaming
/// the personalised installer from pm_server.
/// </summary>
[Route("download")]
[Authorize(Roles = "SuperAdmin,InstitutionAdmin")]
public class DownloadController : Controller
{
    private static readonly HashSet<string> AllowedTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "linux", "windows-installer", "linux-installer"
    };

    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration     _config;

    public DownloadController(IHttpClientFactory httpFactory, IConfiguration config)
    {
        _httpFactory = httpFactory;
        _config      = config;
    }

    [HttpGet("{institutionId:guid}/{target}")]
    public async Task<IActionResult> Download(Guid institutionId, string target, CancellationToken ct)
    {
        if (!AllowedTargets.Contains(target))
            return BadRequest("Unsupported download target.");

        var isSuperAdmin = User.IsInRole("SuperAdmin");
        var instClaim    = User.FindFirstValue("institution_id");
        Guid? callerInst = Guid.TryParse(instClaim, out var g) ? g : null;
        if (!isSuperAdmin && callerInst != institutionId)
            return Forbid();

        var serverUrl = (_config["ServerApiUrl"] ?? "http://server:5000").TrimEnd('/');
        var http = _httpFactory.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{serverUrl}/api/download/{institutionId}/{target.ToLowerInvariant()}");
        var internalKey = _config["InternalApiKey"];
        if (!string.IsNullOrEmpty(internalKey))
            req.Headers.TryAddWithoutValidation("X-Internal-Key", internalKey);
        req.Headers.TryAddWithoutValidation("X-Actor", User.Identity?.Name ?? "unknown");
        req.Headers.TryAddWithoutValidation("X-Actor-Role", User.FindFirstValue(ClaimTypes.Role) ?? "Viewer");
        if (callerInst.HasValue)
            req.Headers.TryAddWithoutValidation("X-Institution-Id", callerInst.Value.ToString());
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        if (!string.IsNullOrEmpty(ip))
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            return StatusCode((int)resp.StatusCode, string.IsNullOrEmpty(body) ? "Download unavailable." : body);
        }

        Response.StatusCode = (int)resp.StatusCode;
        Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        if (resp.Content.Headers.ContentLength.HasValue)
            Response.ContentLength = resp.Content.Headers.ContentLength.Value;
        if (resp.Content.Headers.ContentDisposition != null)
            Response.Headers.ContentDisposition = resp.Content.Headers.ContentDisposition.ToString();
        Response.Headers.CacheControl = "no-store";

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await stream.CopyToAsync(Response.Body, ct);
        return new EmptyResult();
    }
}
