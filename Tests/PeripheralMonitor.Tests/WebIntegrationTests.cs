using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PeripheralMonitor.Shared.Models;
using PeripheralMonitor.Shared.Security;
using PeripheralMonitor.Web.Controllers;
using Xunit;

namespace PeripheralMonitor.Tests;

public sealed class WebIntegrationTests : IAsyncLifetime
{
    private const string InternalKey = "integration-test-internal-key-at-least-32-chars!";
    private static readonly Guid InstA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid InstB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private WebApplication? _fakeServer;
    private string _fakeServerUrl = "";
    private string _dpDir = "";
    private WebApplicationFactory<AuthController>? _factory;
    private readonly List<string> _missingKeyRequests = [];

    public async Task InitializeAsync()
    {
        _dpDir = Path.Combine(Path.GetTempPath(), "pm-web-int-dp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dpDir);

        // Spin up a real local HTTP server pretending to be pm_server
        var sb = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = _dpDir });
        sb.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        _fakeServer = sb.Build();

        // Assert X-Internal-Key on every /api/* call
        _fakeServer.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                var key = ctx.Request.Headers["X-Internal-Key"].FirstOrDefault();
                if (key != InternalKey)
                {
                    lock (_missingKeyRequests) _missingKeyRequests.Add($"{ctx.Request.Method} {ctx.Request.Path}");
                    ctx.Response.StatusCode = 401;
                    return;
                }
            }
            await next();
        });

        _fakeServer.MapGet("/api/demo/captcha", () => Results.Ok(new CaptchaChallengeDto("What is 2 + 2?", "tok123")));

        _fakeServer.MapPost("/api/auth/validate", async (HttpContext ctx) =>
        {
            var req = await ctx.Request.ReadFromJsonAsync<ValidateLoginRequest>();
            return req?.UserName switch
            {
                "superadmin" when req.Password == "GoodPass1!" =>
                    Results.Ok(new ValidateLoginResponse(true, "u-super", "superadmin", "SuperAdmin", null, null)),
                "instadmin" when req.Password == "GoodPass1!" =>
                    Results.Ok(new ValidateLoginResponse(true, "u-inst", "instadmin", "InstitutionAdmin", InstA, "Inst A")),
                "viewer" when req.Password == "GoodPass1!" =>
                    Results.Ok(new ValidateLoginResponse(true, "u-view", "viewer", "Viewer", InstA, "Inst A")),
                "expired" =>
                    Results.Ok(new ValidateLoginResponse(false, "DEMO_EXPIRED", null, null, null, null)),
                "locked" =>
                    Results.Ok(new ValidateLoginResponse(false, "LOCKED_OUT", null, null, null, null)),
                _ => Results.Ok(new ValidateLoginResponse(false, null, null, null, null, null))
            };
        });

        _fakeServer.MapPost("/api/audit", () => Results.Ok());
        _fakeServer.MapGet("/api/audit", () => Results.Ok(Array.Empty<AuditLogDto>()));
        _fakeServer.MapGet("/api/agents", () => Results.Ok(new[]
        {
            new AgentDto { Id = Guid.NewGuid(), InstitutionId = InstA, MachineName = "PC-01", Platform = "Windows", Status = "Approved" }
        }));
        _fakeServer.MapGet("/api/agents/metrics", () => Results.Ok(new[]
        {
            new AgentMetricsDto { AgentId = Guid.NewGuid(), InstitutionId = InstA, InstitutionName = "Inst A", MachineName = "PC-01", Platform = "Windows", Online = true }
        }));
        _fakeServer.MapGet("/api/agents/subgroups", (HttpContext ctx) =>
        {
            // Match real pm_server: Viewer gets 403 on subgroups
            var role = ctx.Request.Headers["X-Actor-Role"].FirstOrDefault();
            if (role == "Viewer") return Results.StatusCode(403);
            return Results.Ok(new[] { "Lab1" });
        });
        _fakeServer.MapGet("/api/events", () => Results.Ok(new[]
        {
            new DeviceEventDto { Id = 1, MachineName = "PC-01", EventType = "Connected", DeviceId = "USB\\1", FriendlyName = "Mouse", Category = "Mouse", Status = "OK", Timestamp = DateTime.UtcNow }
        }));
        _fakeServer.MapGet("/api/institutions", () => Results.Ok(new[]
        {
            new InstitutionDto { Id = InstA, Name = "Inst A", Slug = "inst-a", Type = "University", ContactEmail = "a@test.local" }
        }));
        _fakeServer.MapGet("/api/users", () => Results.Ok(Array.Empty<UserDto>()));
        _fakeServer.MapGet("/api/features", () => Results.Ok(Array.Empty<FeatureStateDto>()));
        _fakeServer.MapGet("/api/features/mine", (HttpContext ctx) =>
        {
            var role = ctx.Request.Headers["X-Actor-Role"].FirstOrDefault();
            if (role == "Viewer") return Results.StatusCode(403);
            return Results.Ok(new[] { new FeatureStateDto { Key = "reports", Name = "Reports", Effective = true } });
        });
        _fakeServer.MapGet("/api/contact", (HttpContext ctx) =>
            ctx.Request.Headers["X-Actor-Role"].FirstOrDefault() == "SuperAdmin"
                ? Results.Ok(Array.Empty<ContactMessageDto>())
                : Results.StatusCode(403));
        _fakeServer.MapGet("/api/contact/unread-count", (HttpContext ctx) =>
            ctx.Request.Headers["X-Actor-Role"].FirstOrDefault() == "SuperAdmin"
                ? Results.Ok(new { count = 0 })
                : Results.StatusCode(403));
        _fakeServer.MapGet("/api/download/{instId:guid}/{target}", (Guid instId, string target) =>
            Results.File(Encoding.UTF8.GetBytes($"FAKE-INSTALLER-{instId}-{target}"), "application/octet-stream", $"setup-{target}.bin"));
        _fakeServer.MapGet("/api/agents/{id:guid}/audit", (Guid id) =>
            Results.Ok(new SystemAuditReport
            {
                CommandId = "c1",
                Success = true,
                MachineName = "HOME-PC",
                OsDescription = "Microsoft Windows 11 Pro",
                TargetDrive = "C:\\",
                DriveTotalGb = 500,
                DriveFreeGb = 220,
                SecurityScore = 84,
                TotalSoftwareCount = 2,
                OutdatedSoftwareCount = 1,
                NetworkExposedPorts = 1,
                RiskyOpenPorts = 1,
                UpdateCheckPerformed = true,
                UpdateCheckNote = "Checked via winget — 1 package update(s) available.",
                Software =
                [
                    new InstalledSoftwareItem { Name = "Google Chrome", Version = "120.0", LatestVersion = "131.0", IsOutdated = true, InstallDrive = "C:\\" },
                    new InstalledSoftwareItem { Name = "7-Zip", Version = "24.08", IsOutdated = false, InstallDrive = "C:\\" }
                ],
                OpenPorts = [SecurityAuditAnalyzer.ClassifyPort("TCP", "0.0.0.0", 3389, 1000, "svchost")],
                SecurityChecks = [new SecurityCheckItem { Category = "Firewall", Title = "Windows Defender Firewall", Status = "Pass", CurrentValue = "Enabled", Recommendation = "Keep enabled" }]
            }));

        await _fakeServer.StartAsync();
        _fakeServerUrl = _fakeServer.Urls.First();

        _factory = new WebApplicationFactory<AuthController>()
            .WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Production");
                b.UseSetting("DataProtection:KeyDirectory", _dpDir);
                b.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ServerApiUrl"] = _fakeServerUrl,
                        ["InternalApiKey"] = InternalKey,
                        ["DataProtection:KeyDirectory"] = _dpDir,
                        ["PublicUrl"] = "https://monitorhubs.net"
                    });
                });
            });
    }

    public async Task DisposeAsync()
    {
        if (_factory != null) await _factory.DisposeAsync();
        if (_fakeServer != null) await _fakeServer.DisposeAsync();
        if (Directory.Exists(_dpDir))
        {
            try { Directory.Delete(_dpDir, recursive: true); } catch { }
        }
    }

    private HttpClient CreateClient() => _factory!.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = true
    });

    private static string ExtractAntiforgeryToken(string html)
    {
        var m = Regex.Match(html, @"name=""__RequestVerificationToken""[^>]*value=""([^""]+)""");
        Assert.True(m.Success, "Expected __RequestVerificationToken hidden input in rendered HTML.");
        return m.Groups[1].Value;
    }

    private async Task<HttpClient> LoginAsAsync(string username, string password)
    {
        var client = CreateClient();
        var loginPage = await client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.OK, loginPage.StatusCode);
        var token = ExtractAntiforgeryToken(await loginPage.Content.ReadAsStringAsync());

        var resp = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = password,
            ["__RequestVerificationToken"] = token
        }));
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/dashboard", resp.Headers.Location?.ToString());
        return client;
    }

    [Fact]
    public async Task PublicEndpointsAndPages_Return200()
    {
        using var client = CreateClient();
        var seoPages = new[]
        {
            "/", "/remote-desktop", "/usb-monitoring", "/pc-security-audit", "/architecture-security", "/demo"
        };

        foreach (var path in new[] { "/health", "/robots.txt", "/sitemap.xml", "/llms.txt", "/llms-full.txt", "/login" }.Concat(seoPages))
        {
            var r = await client.GetAsync(path);
            var body = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"{path} returned {(int)r.StatusCode}");

            if (path == "/robots.txt")
            {
                Assert.Contains("OAI-SearchBot", body);
                Assert.Contains("PerplexityBot", body);
                Assert.Contains("Claude-SearchBot", body);
                Assert.Contains("https://monitorhubs.net/sitemap.xml", body);
                Assert.Contains("llms.txt", body);
            }
            else if (path == "/sitemap.xml")
            {
                foreach (var sp in seoPages)
                    Assert.Contains($"https://monitorhubs.net{sp}</loc>", body);
            }
            else if (path is "/llms.txt" or "/llms-full.txt")
            {
                Assert.Contains("Peripheral Monitor (MonitorHubs)", body);
                Assert.Contains("Cloudflare Tunnel", body);
            }
            else if (path == "/")
            {
                Assert.Contains("personal work PCs", body);
                Assert.Contains("software audit", body);
                Assert.Contains("Cloudflare Tunnel", body);
                Assert.Contains("MonitorHubs", body);
            }
            else if (seoPages.Contains(path) && path != "/demo")
            {
                Assert.Contains("application/ld+json", body);
                Assert.Contains($"https://monitorhubs.net{path}", body);
            }
        }
        Assert.Empty(_missingKeyRequests);
    }

    [Fact]
    public async Task AuthLoginAndLogout_EnforceAntiforgeryAndErrorMarkers()
    {
        using var client = CreateClient();

        // Missing CSRF token -> 400 BadRequest (never 500)
        var noCsrf = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "superadmin",
            ["password"] = "GoodPass1!"
        }));
        Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);

        // Fetch valid token
        var loginHtml = await (await client.GetAsync("/login")).Content.ReadAsStringAsync();
        var tok = ExtractAntiforgeryToken(loginHtml);

        // Expired demo -> /login?demoExpired=true
        var expired = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "expired", ["password"] = "x", ["__RequestVerificationToken"] = tok
        }));
        Assert.Equal(HttpStatusCode.Redirect, expired.StatusCode);
        Assert.Equal("/login?demoExpired=true", expired.Headers.Location?.ToString());

        // Locked out -> /login?lockedOut=true
        var locked = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "locked", ["password"] = "x", ["__RequestVerificationToken"] = tok
        }));
        Assert.Equal(HttpStatusCode.Redirect, locked.StatusCode);
        Assert.Equal("/login?lockedOut=true", locked.Headers.Location?.ToString());

        // GET /auth/logout must NOT be allowed (prevents GET logout CSRF)
        var getLogout = await client.GetAsync("/auth/logout");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, getLogout.StatusCode);
    }

    [Fact]
    public async Task SuperAdmin_CanRenderAllDashboardPages_AndLogoutWithCsrf()
    {
        using var client = await LoginAsAsync("superadmin", "GoodPass1!");

        string? logoutToken = null;
        foreach (var path in new[]
        {
            "/dashboard", "/agents", "/events", "/analytics", "/metrics", "/security-audit",
            "/features", "/reports", "/users", "/audit", "/messages", "/institutions"
        })
        {
            var r = await client.GetAsync(path);
            var body = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"Page {path} returned {(int)r.StatusCode}: {body[..Math.Min(300, body.Length)]}");
            if (path == "/dashboard")
                logoutToken = ExtractAntiforgeryToken(body);
        }

        // POST /auth/logout without token -> 400
        var badLogout = await client.PostAsync("/auth/logout", new FormUrlEncodedContent([]));
        Assert.Equal(HttpStatusCode.BadRequest, badLogout.StatusCode);

        // POST /auth/logout with rendered MainLayout token -> 302 to "/"
        var okLogout = await client.PostAsync("/auth/logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = logoutToken!
        }));
        Assert.Equal(HttpStatusCode.Redirect, okLogout.StatusCode);
        Assert.Equal("/", okLogout.Headers.Location?.ToString());
        Assert.Empty(_missingKeyRequests);
    }

    [Fact]
    public async Task Viewer_CanOpenAgentsAndMetricsWithout403Crash_AndCannotDownload()
    {
        using var client = await LoginAsAsync("viewer", "GoodPass1!");

        foreach (var path in new[] { "/dashboard", "/agents", "/events", "/analytics", "/metrics", "/security-audit" })
        {
            var r = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        // Viewer must be blocked from downloading agent installers (403 or redirect to AccessDenied)
        var dl = await client.GetAsync($"/download/{InstA}/windows-installer");
        Assert.NotEqual(HttpStatusCode.OK, dl.StatusCode);
        Assert.Empty(_missingKeyRequests);
    }

    [Fact]
    public async Task InstitutionAdmin_DownloadProxyEnforcesTenantIsolation()
    {
        using var client = await LoginAsAsync("instadmin", "GoodPass1!");

        // Own institution -> 200 OK with installer payload
        var own = await client.GetAsync($"/download/{InstA}/windows-installer");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        var content = await own.Content.ReadAsStringAsync();
        Assert.Contains($"FAKE-INSTALLER-{InstA}-windows-installer", content);

        // Other institution -> forbidden (must NOT succeed)
        var other = await client.GetAsync($"/download/{InstB}/windows-installer");
        Assert.NotEqual(HttpStatusCode.OK, other.StatusCode);
        Assert.Empty(_missingKeyRequests);
    }

    [Fact]
    public void AllWebControllerFilters_AndDataProtectionXmlEncryption_ResolveCleanly()
    {
        // Trigger host startup
        using var _ = CreateClient();

        var provider = _factory!.Services.GetRequiredService<IActionDescriptorCollectionProvider>();
        var actions = provider.ActionDescriptors.Items.OfType<ControllerActionDescriptor>().ToList();
        Assert.NotEmpty(actions);

        var filterProviders = _factory.Services.GetServices<IFilterProvider>().OrderBy(p => p.Order).ToArray();
        using var scope = _factory.Services.CreateScope();
        foreach (var cad in actions)
        {
            var httpCtx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            var actionCtx = new ActionContext(httpCtx, new RouteData(), cad);
            var items = cad.FilterDescriptors.Select(d => new FilterItem(d)).ToList();
            var fpCtx = new FilterProviderContext(actionCtx, items);
            foreach (var fp in filterProviders) fp.OnProvidersExecuting(fpCtx);
            foreach (var fp in filterProviders.Reverse()) fp.OnProvidersExecuted(fpCtx);
        }

        // Verify DataProtection key file is encrypted on disk with AES-GCM
        var dp = _factory.Services.GetRequiredService<IDataProtectionProvider>();
        var p = dp.CreateProtector("web-test");
        Assert.Equal("hello", p.Unprotect(p.Protect("hello")));
        var keyFiles = Directory.GetFiles(_dpDir, "key-*.xml");
        Assert.NotEmpty(keyFiles);
        var xml = File.ReadAllText(keyFiles[0]);
        Assert.Contains("encryptedSecret", xml);
        Assert.DoesNotContain("<masterKey>", xml);
    }
}
