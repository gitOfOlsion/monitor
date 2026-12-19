using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using PeripheralMonitor.Agent.Services;
using PeripheralMonitor.Server.Controllers;
using PeripheralMonitor.Server.Data;
using PeripheralMonitor.Server.Hubs;
using PeripheralMonitor.Server.Services;
using PeripheralMonitor.Shared.Models;
using PeripheralMonitor.Shared.Security;
using Xunit;

namespace PeripheralMonitor.Tests;

public sealed class ServerIntegrationTests : IAsyncLifetime
{
    private const string JwtSecret = "server-integration-test-jwt-secret-min-32-chars!!";
    private const string InternalKey = "server-integration-test-internal-key-min-32-chars!";
    private static readonly Guid InstA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private WebApplication? _app;
    private string _baseUrl = "";
    private string _dpDir = "";

    public async Task InitializeAsync()
    {
        _dpDir = Path.Combine(Path.GetTempPath(), "pm-srv-int-dp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dpDir);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ContentRootPath = _dpDir
        });
        builder.Host.UseDefaultServiceProvider(o =>
        {
            o.ValidateScopes = true;
            o.ValidateOnBuild = true;
        });
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=127.0.0.1;Port=1;Database=pm_test;Username=u;Password=p;GSS Encryption Mode=Disable",
            ["Jwt:Secret"] = JwtSecret,
            ["InternalApiKey"] = InternalKey,
            ["GuacamoleSecret"] = "server-integration-test-guacamole-secret-32-chars!",
            ["GuacamoleJsonKey"] = "0123456789abcdef0123456789abcdef",
            ["DataProtection:KeyDirectory"] = _dpDir,
            ["PublicUrl"] = "https://monitorhubs.net"
        });

        builder.Services.AddDbContextFactory<AppDbContext>(o =>
            o.UseNpgsql(builder.Configuration.GetConnectionString("Postgres")));

        builder.Services.AddIdentity<AppUser, IdentityRole>(o =>
        {
            o.Password.RequireDigit = true; o.Password.RequiredLength = 8;
            o.Password.RequireNonAlphanumeric = false; o.SignIn.RequireConfirmedAccount = false;
            o.Lockout.AllowedForNewUsers = true;
            o.Lockout.MaxFailedAccessAttempts = 5;
            o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
        })
        .AddEntityFrameworkStores<AppDbContext>().AddDefaultTokenProviders();

        builder.Services.ConfigureApplicationCookie(o =>
        {
            o.Events.OnRedirectToLogin = ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            o.Events.OnRedirectToAccessDenied = ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });

        CredentialEncryption.Configure(builder.Configuration, isProduction: true);
        var internalApiKey = InternalKeyAuthenticationHandler.ResolveExpectedKey(builder.Configuration);

        builder.Services.AddDataProtection()
            .SetApplicationName("PeripheralMonitor.Server")
            .PersistKeysToFileSystem(new DirectoryInfo(_dpDir));
        builder.Services.Configure<KeyManagementOptions>(o =>
            o.XmlEncryptor = new AesGcmXmlEncryptor(internalApiKey));

        var jwtKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecret));
        builder.Services.AddAuthentication(o => { o.DefaultAuthenticateScheme = "Smart"; o.DefaultChallengeScheme = "Smart"; })
            .AddPolicyScheme("Smart", "Smart", o =>
            {
                o.ForwardDefaultSelector = ctx =>
                {
                    if (ctx.Request.Headers.ContainsKey(InternalKeyAuthenticationHandler.HeaderName))
                        return InternalKeyAuthenticationHandler.SchemeName;
                    if (ctx.Request.Path.StartsWithSegments("/monitor"))
                        return JwtBearerDefaults.AuthenticationScheme;
                    return IdentityConstants.ApplicationScheme;
                };
            })
            .AddScheme<AuthenticationSchemeOptions, InternalKeyAuthenticationHandler>(
                InternalKeyAuthenticationHandler.SchemeName, _ => { })
            .AddJwtBearer(o =>
            {
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true,
                    ValidateIssuerSigningKey = true, ValidIssuer = "PeripheralMonitor", ValidAudience = "Agent",
                    IssuerSigningKey = jwtKey
                };
                o.Events = new JwtBearerEvents
                {
                    OnMessageReceived = ctx =>
                    {
                        var t = ctx.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(t) && ctx.HttpContext.Request.Path.StartsWithSegments("/monitor"))
                            ctx.Token = t;
                        return Task.CompletedTask;
                    }
                };
            });

        builder.Services.AddAuthorization(o => o.AddPolicy("AgentOrDashboard", p => p.RequireAuthenticatedUser()));
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddFixedWindowLimiter("auth", opt => { opt.PermitLimit = 20; opt.Window = TimeSpan.FromMinutes(1); opt.QueueLimit = 0; });
            o.AddFixedWindowLimiter("public-form", opt => { opt.PermitLimit = 10; opt.Window = TimeSpan.FromMinutes(1); opt.QueueLimit = 0; });
        });
        builder.Services.AddSignalR(o =>
        {
            o.EnableDetailedErrors = true;
            o.MaximumReceiveMessageSize = 72L * 1024 * 1024;
        });

        builder.Services.AddSingleton<MetricsService>();
        builder.Services.AddSingleton<AgentService>();
        builder.Services.AddSingleton<AgentConnectionRegistry>();
        builder.Services.AddSingleton<TunnelManager>();
        builder.Services.AddHttpClient();
        builder.Services.AddScoped<UserService>();
        builder.Services.AddScoped<FeatureService>();
        builder.Services.AddSingleton<CaptchaService>();
        builder.Services.AddScoped<DemoService>();
        builder.Services.AddScoped<ContactService>();
        builder.Services.AddScoped<AuditService>();
        builder.Services.AddSingleton<AgentPackageService>();
        builder.Services.AddControllers()
            .AddApplicationPart(typeof(AgentsController).Assembly)
            .AddControllersAsServices();

        _app = builder.Build();
        _app.UseRateLimiter();
        _app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                var presented = ctx.Request.Headers[InternalKeyAuthenticationHandler.HeaderName].FirstOrDefault();
                if (!InternalKeyAuthenticationHandler.IsValidKey(presented, internalApiKey))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Unauthorized internal API call." });
                    return;
                }
            }
            await next();
        });
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        _app.MapHub<MonitorHub>("/monitor");
        _app.MapGet("/health", () => Results.Ok(new { status = "ok", ts = DateTime.UtcNow }));

        await _app.StartAsync();
        _baseUrl = _app.Urls.First();
    }

    public async Task DisposeAsync()
    {
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
        if (Directory.Exists(_dpDir))
        {
            try { Directory.Delete(_dpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AllServerControllersAndFilters_ResolveFromDiWithoutError()
    {
        var provider = _app!.Services.GetRequiredService<IActionDescriptorCollectionProvider>();
        var controllerActions = provider.ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .ToList();
        Assert.NotEmpty(controllerActions);

        var filterProviders = _app.Services.GetServices<IFilterProvider>().OrderBy(p => p.Order).ToArray();

        using var scope = _app.Services.CreateScope();
        var testedControllers = new HashSet<Type>();
        foreach (var cad in controllerActions)
        {
            if (testedControllers.Add(cad.ControllerTypeInfo.AsType()))
            {
                var instance = scope.ServiceProvider.GetRequiredService(cad.ControllerTypeInfo.AsType());
                Assert.NotNull(instance);
            }

            // Ensure every action's filters (e.g. [Authorize], [ValidateAntiForgeryToken], etc.) can be instantiated from DI
            var httpCtx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            var actionCtx = new ActionContext(httpCtx, new RouteData(), cad);
            var items = cad.FilterDescriptors
                .Select(d => new FilterItem(d))
                .ToList();
            var fpCtx = new FilterProviderContext(actionCtx, items);
            foreach (var fp in filterProviders) fp.OnProvidersExecuting(fpCtx);
            foreach (var fp in filterProviders.Reverse()) fp.OnProvidersExecuted(fpCtx);
        }

        Assert.True(testedControllers.Count >= 10, $"Expected at least 10 server controllers, found {testedControllers.Count}");
    }

    [Fact]
    public async Task HealthAndInternalApiGuard_Enforce401And403Never302()
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(_baseUrl)
        };

        // /health is publicly accessible (Docker healthcheck + Caddy)
        var health = await http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // /api/* without X-Internal-Key -> 401
        var noKey = await http.GetAsync("/api/agents");
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

        // /api/* with wrong X-Internal-Key -> 401
        using var wrongKeyReq = new HttpRequestMessage(HttpMethod.Get, "/api/agents");
        wrongKeyReq.Headers.Add("X-Internal-Key", "wrong-key-value");
        var wrongKey = await http.SendAsync(wrongKeyReq);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongKey.StatusCode);

        // /api/* with valid X-Internal-Key but NO actor headers -> 403 Forbidden (NOT 302!)
        using var noActorReq = new HttpRequestMessage(HttpMethod.Get, "/api/agents");
        noActorReq.Headers.Add("X-Internal-Key", InternalKey);
        var noActor = await http.SendAsync(noActorReq);
        Assert.Equal(HttpStatusCode.Forbidden, noActor.StatusCode);

        // /api/* with InstitutionAdmin role but missing X-Actor-InstitutionId -> 403 Forbidden (fail-closed!)
        using var missingInstReq = new HttpRequestMessage(HttpMethod.Get, "/api/agents");
        missingInstReq.Headers.Add("X-Internal-Key", InternalKey);
        missingInstReq.Headers.Add("X-Actor-Role", "InstitutionAdmin");
        var missingInst = await http.SendAsync(missingInstReq);
        Assert.Equal(HttpStatusCode.Forbidden, missingInst.StatusCode);

        // /api/demo/captcha with valid X-Internal-Key -> 200 OK (no DB needed)
        using var captchaReq = new HttpRequestMessage(HttpMethod.Get, "/api/demo/captcha");
        captchaReq.Headers.Add("X-Internal-Key", InternalKey);
        var captcha = await http.SendAsync(captchaReq);
        Assert.Equal(HttpStatusCode.OK, captcha.StatusCode);
    }

    [Fact]
    public async Task MonitorHub_EnforcesJwtAndInternalKeyAuth_AndBlocksAgentFromDashboardGroup()
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(_baseUrl)
        };

        // Unauthenticated negotiate -> 401
        var unauth = await http.PostAsync("/monitor/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Forged JWT -> 401
        using var badJwtReq = new HttpRequestMessage(HttpMethod.Post, "/monitor/negotiate?negotiateVersion=1");
        badJwtReq.Headers.Add("Authorization", "Bearer not.a.valid.jwt");
        var badJwt = await http.SendAsync(badJwtReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badJwt.StatusCode);

        // Wrong internal key -> 401
        using var badInternalReq = new HttpRequestMessage(HttpMethod.Post, "/monitor/negotiate?negotiateVersion=1");
        badInternalReq.Headers.Add("X-Internal-Key", "wrong-key");
        var badInternal = await http.SendAsync(badInternalReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badInternal.StatusCode);

        // Real SignalR connection as internal dashboard (pm_web RealtimeService path) -> connects & JoinDashboard succeeds
        await using var webHub = new HubConnectionBuilder()
            .WithUrl(_baseUrl + "/monitor", o => o.Headers["X-Internal-Key"] = InternalKey)
            .Build();
        await webHub.StartAsync();
        Assert.Equal(HubConnectionState.Connected, webHub.State);
        await webHub.InvokeAsync("JoinDashboard", "SuperAdmin", (string?)null);

        // Real SignalR connection as Agent JWT -> connects, but JoinDashboard MUST throw HubException
        var agentJwt = JwtHelper.GenerateAgentToken("TEST-PC", "AA:BB:CC:DD:EE:FF", InstA, JwtSecret);
        await using var agentHub = new HubConnectionBuilder()
            .WithUrl(_baseUrl + "/monitor", o => o.AccessTokenProvider = () => Task.FromResult<string?>(agentJwt))
            .Build();
        await agentHub.StartAsync();
        Assert.Equal(HubConnectionState.Connected, agentHub.State);
        var hubEx = await Assert.ThrowsAsync<HubException>(() =>
            agentHub.InvokeAsync("JoinDashboard", "SuperAdmin", (string?)null));
        Assert.Contains("Unauthorized", hubEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DataProtectionKeys_AreEncryptedOnDiskWithAesGcm()
    {
        var dp = _app!.Services.GetRequiredService<IDataProtectionProvider>();
        var protector = dp.CreateProtector("test-purpose");
        var cipher = protector.Protect("sensitive-cookie-payload");
        Assert.Equal("sensitive-cookie-payload", protector.Unprotect(cipher));

        var keyFiles = Directory.GetFiles(_dpDir, "key-*.xml");
        Assert.NotEmpty(keyFiles);
        var xml = File.ReadAllText(keyFiles[0]);
        Assert.Contains("encryptedSecret", xml);
        Assert.Contains(nameof(AesGcmXmlDecryptor), xml);
        Assert.DoesNotContain("<masterKey>", xml);
    }

    [Fact]
    public async Task MonitorHub_SystemAuditRoundTrip_WorksEndToEndAndChecksCapabilities()
    {
        var connections = _app!.Services.GetRequiredService<AgentConnectionRegistry>();
        var hubCtx = _app.Services.GetRequiredService<IHubContext<MonitorHub>>();

        // 1. Old agent without capabilities -> HasCapability must be false (avoids 60s timeout)
        var oldAgentId = Guid.NewGuid();
        connections.Register(oldAgentId, "old-conn");
        connections.SetCapabilities(oldAgentId, null);
        Assert.False(connections.HasCapability(oldAgentId, FeatureCatalog.SecurityAudit));
        connections.Unregister("old-conn");

        // 2. Live SignalR round-trip: Server sends RunSystemAudit -> Agent runs SystemAuditService -> Server receives & caches report
        var agentId = Guid.NewGuid();
        var agentJwt = JwtHelper.GenerateAgentToken("AUDIT-PC", "AA:BB:CC:DD:EE:01", InstA, JwtSecret);
        var auditSvc = new SystemAuditService(NullLogger<SystemAuditService>.Instance);

        await using var agentHub = new HubConnectionBuilder()
            .WithUrl(_baseUrl + "/monitor", o => o.AccessTokenProvider = () => Task.FromResult<string?>(agentJwt))
            .Build();

        Exception? handlerEx = null;
        agentHub.On<string>("RunSystemAudit", cmdId =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var rep = await auditSvc.RunAuditAsync(cmdId);
                    await agentHub.SendAsync("SystemAuditResult", rep);
                }
                catch (Exception ex) { handlerEx = ex; }
            });
        });

        await agentHub.StartAsync();
        Assert.NotNull(agentHub.ConnectionId);

        connections.Register(agentId, agentHub.ConnectionId!);
        connections.SetCapabilities(agentId, [FeatureCatalog.SecurityAudit]);
        Assert.True(connections.HasCapability(agentId, FeatureCatalog.SecurityAudit));

        var commandId = Guid.NewGuid().ToString("N");
        var waitTask = connections.WaitForResult<SystemAuditReport>(commandId, agentId, TimeSpan.FromSeconds(30),
            () => new SystemAuditReport { CommandId = commandId, Success = false, Message = $"Timed out (handlerEx={handlerEx})" });

        await hubCtx.Clients.Client(agentHub.ConnectionId!).SendAsync("RunSystemAudit", commandId);
        var report = await waitTask;

        Assert.True(report.Success, report.Message);
        Assert.Equal(commandId, report.CommandId);
        Assert.NotEmpty(report.SecurityChecks);
        Assert.NotEmpty(report.OpenPorts);
        Assert.Same(report, connections.GetLatestAudit(agentId));
    }
}
