using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Web.Controllers;

[Route("auth")]
public class AuthController : Controller
{
    private readonly IHttpClientFactory      _httpFactory;
    private readonly IConfiguration          _config;
    private readonly ILogger<AuthController> _logger;

    public AuthController(IHttpClientFactory httpFactory, IConfiguration config, ILogger<AuthController> logger)
    {
        _httpFactory = httpFactory;
        _config      = config;
        _logger      = logger;
    }

    private HttpRequestMessage CreateInternalRequest(HttpMethod method, string url, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        var key = _config["InternalApiKey"];
        if (!string.IsNullOrEmpty(key))
            req.Headers.TryAddWithoutValidation("X-Internal-Key", key);
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        if (!string.IsNullOrEmpty(ip))
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
        if (body != null)
            req.Content = JsonContent.Create(body);
        return req;
    }

    // POST /auth/login — validate against Server's user database
    [HttpPost("login")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(
        [FromForm] string? username,
        [FromForm] string? password,
        [FromForm] string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return Redirect("/login?showError=true");

        var serverUrl = _config["ServerApiUrl"] ?? "http://server:5000";
        var http = _httpFactory.CreateClient();
        http.BaseAddress = new Uri(serverUrl);

        ValidateLoginResponse? result = null;
        try
        {
            using var req = CreateInternalRequest(HttpMethod.Post, "/api/auth/validate",
                new ValidateLoginRequest(username.Trim(), password));
            using var resp = await http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
                result = await resp.Content.ReadFromJsonAsync<ValidateLoginResponse>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Login validation call failed");
            return Redirect("/login?showError=true");
        }

        if (result is not { Success: true })
        {
            _logger.LogWarning("Failed login: {User} from {IP}",
                username, HttpContext.Connection.RemoteIpAddress);
            if (result?.UserId == "DEMO_EXPIRED")
                return Redirect("/login?demoExpired=true");
            if (result?.UserId == "LOCKED_OUT")
                return Redirect("/login?lockedOut=true");
            return Redirect("/login?showError=true");
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name,           result.UserName ?? username.Trim()),
            new(ClaimTypes.Role,           result.Role ?? "Viewer"),
            new("user_id",                 result.UserId ?? ""),
        };
        if (result.InstitutionId.HasValue)
            claims.Add(new Claim("institution_id", result.InstitutionId.Value.ToString()));
        if (!string.IsNullOrEmpty(result.InstitutionName))
            claims.Add(new Claim("institution_name", result.InstitutionName));

        await HttpContext.SignInAsync("Cookies",
            new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies")),
            new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8) });

        _logger.LogInformation("Login: {User} ({Role})", result.UserName, result.Role);
        var safe = string.IsNullOrEmpty(returnUrl) || !Url.IsLocalUrl(returnUrl) || returnUrl == "/" ? "/dashboard" : returnUrl;
        return LocalRedirect(safe);
    }

    [HttpPost("logout")]
    [Authorize]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        var user = HttpContext.User.Identity?.Name ?? "unknown";
        var role = HttpContext.User.FindFirstValue(ClaimTypes.Role) ?? "?";
        var instRaw = HttpContext.User.FindFirstValue("institution_id");
        Guid? inst = Guid.TryParse(instRaw, out var g) ? g : null;

        try
        {
            var serverUrl = _config["ServerApiUrl"] ?? "http://server:5000";
            var http = _httpFactory.CreateClient();
            http.BaseAddress = new Uri(serverUrl);
            using var req = CreateInternalRequest(HttpMethod.Post, "/api/audit",
                new CreateAuditRequest(user, role, inst, "auth.logout", user, null,
                    HttpContext.Connection.RemoteIpAddress?.ToString()));
            using var _ = await http.SendAsync(req);
        }
        catch { /* best effort */ }

        await HttpContext.SignOutAsync("Cookies");
        return Redirect("/");
    }
}
