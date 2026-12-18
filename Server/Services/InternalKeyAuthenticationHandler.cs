using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace PeripheralMonitor.Server.Services;

/// <summary>
/// Authenticates internal service-to-service connections (pm_web -> pm_server)
/// presenting a matching X-Internal-Key header using constant-time comparison.
/// </summary>
public sealed class InternalKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "InternalKey";
    public const string HeaderName = "X-Internal-Key";

    private readonly IConfiguration _config;

    public InternalKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IConfiguration config)
        : base(options, logger, encoder)
    {
        _config = config;
    }

    public static string ResolveExpectedKey(IConfiguration config)
    {
        var key = config["InternalApiKey"];
        if (!string.IsNullOrWhiteSpace(key)) return key;
        key = config["Jwt:Secret"];
        if (!string.IsNullOrWhiteSpace(key)) return key;
        throw new InvalidOperationException("InternalApiKey or Jwt:Secret must be configured.");
    }

    public static bool IsValidKey(string? presented, string expected)
    {
        if (string.IsNullOrEmpty(presented) || string.IsNullOrEmpty(expected)) return false;
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderName, out var values))
            return Task.FromResult(AuthenticateResult.NoResult());

        var presented = values.FirstOrDefault();
        var expected = ResolveExpectedKey(_config);
        if (!IsValidKey(presented, expected))
            return Task.FromResult(AuthenticateResult.Fail("Invalid internal API key."));

        var claims = new[]
        {
            new Claim(ClaimTypes.Name, "internal-web"),
            new Claim("auth_kind", "internal")
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}
