using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using PeripheralMonitor.Server.Data;
using PeripheralMonitor.Server.Hubs;
using PeripheralMonitor.Server.Services;
using Serilog;
using Serilog.Events;

Log.Logger = new LoggerConfiguration().MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .WriteTo.Console().CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog((ctx, svc, cfg) =>
        cfg.ReadFrom.Configuration(ctx.Configuration).ReadFrom.Services(svc)
           .Enrich.FromLogContext().Enrich.WithMachineName().Enrich.WithThreadId()
           .Enrich.WithProperty("Application", "Server")
           .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
           .WriteTo.Seq(ctx.Configuration["Seq:Url"] ?? "http://seq:5341"));

    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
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

    // Prevent Identity cookie scheme from turning API 401/403 into 302 redirects to /Account/AccessDenied.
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

    var jwtSecret = builder.Configuration["Jwt:Secret"];
    if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
        throw new InvalidOperationException("Jwt:Secret must be configured and at least 32 characters.");
    if (builder.Environment.IsProduction() && jwtSecret.Contains("CHANGE_TO", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Jwt:Secret cannot use the placeholder value in Production.");

    CredentialEncryption.Configure(builder.Configuration, builder.Environment.IsProduction());
    var internalApiKey = InternalKeyAuthenticationHandler.ResolveExpectedKey(builder.Configuration);

    var dpBuilder = builder.Services.AddDataProtection()
        .SetApplicationName("PeripheralMonitor.Server");
    var dpKeyDir = builder.Configuration["DataProtection:KeyDirectory"];
    if (!string.IsNullOrWhiteSpace(dpKeyDir))
    {
        Directory.CreateDirectory(dpKeyDir);
        dpBuilder.PersistKeysToFileSystem(new DirectoryInfo(dpKeyDir));
    }
    builder.Services.Configure<KeyManagementOptions>(o =>
        o.XmlEncryptor = new AesGcmXmlEncryptor(internalApiKey));

    var jwtKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret));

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
        o.AddFixedWindowLimiter("auth", opt =>
        {
            opt.PermitLimit = 20;
            opt.Window = TimeSpan.FromMinutes(1);
            opt.QueueLimit = 0;
        });
        o.AddFixedWindowLimiter("public-form", opt =>
        {
            opt.PermitLimit = 10;
            opt.Window = TimeSpan.FromMinutes(1);
            opt.QueueLimit = 0;
        });
    });

    builder.Services.AddSignalR(o =>
    {
        o.EnableDetailedErrors = builder.Environment.IsDevelopment();
        // File transfers travel as Base64 inside a hub message. The agent caps files
        // at 50 MB; Base64 inflates that by ~33% (~67 MB), so allow 72 MB of headroom.
        o.MaximumReceiveMessageSize = 72L * 1024 * 1024;
        o.KeepAliveInterval = TimeSpan.FromSeconds(15);
    });
    builder.Services.AddCors(o => o.AddPolicy("Dev", p =>
        p.AllowAnyMethod().AllowAnyHeader().SetIsOriginAllowed(_ => true).AllowCredentials()));

    // AgentService only depends on singletons (IDbContextFactory, IConfiguration, MetricsService, ILogger),
    // so registering it as Singleton avoids captive-dependency crashes with BackgroundServices.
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

    if (builder.Configuration.GetValue<bool>("Discovery:Enabled", defaultValue: false))
        builder.Services.AddHostedService<DiscoveryHostedService>();
    builder.Services.AddHostedService<OfflineDetectorService>();
    builder.Services.AddHostedService<DemoPurgeService>();
    builder.Services.AddControllers().AddJsonOptions(o =>
        o.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles);

    var app = builder.Build();

    using (var scope = app.Services.CreateScope())
    {
        var db      = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var roleMgr = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        await db.Database.EnsureCreatedAsync();

        // Add new columns/tables to existing deployments safely on startup.
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE EXTENSION IF NOT EXISTS pgcrypto;
            ALTER TABLE ""agents"" ADD COLUMN IF NOT EXISTS ""CpuName""      TEXT;
            ALTER TABLE ""agents"" ADD COLUMN IF NOT EXISTS ""CpuCores""     INTEGER;
            ALTER TABLE ""agents"" ADD COLUMN IF NOT EXISTS ""RamMb""        BIGINT;
            ALTER TABLE ""agents"" ADD COLUMN IF NOT EXISTS ""DiskInfo""     TEXT;
            ALTER TABLE ""agents"" ADD COLUMN IF NOT EXISTS ""Subgroup""     TEXT;
            ALTER TABLE ""agents"" ADD COLUMN IF NOT EXISTS ""LoggedInUser"" TEXT;
            ALTER TABLE ""institutions"" ADD COLUMN IF NOT EXISTS ""IsDemo""               BOOLEAN NOT NULL DEFAULT FALSE;
            ALTER TABLE ""institutions"" ADD COLUMN IF NOT EXISTS ""ExpiresAt""            TIMESTAMPTZ;
            ALTER TABLE ""institutions"" ADD COLUMN IF NOT EXISTS ""PurgeAt""              TIMESTAMPTZ;
            ALTER TABLE ""institutions"" ADD COLUMN IF NOT EXISTS ""RdpUsername""          TEXT;
            ALTER TABLE ""institutions"" ADD COLUMN IF NOT EXISTS ""RdpPasswordEncrypted"" TEXT;
            ALTER TABLE ""institutions"" ADD COLUMN IF NOT EXISTS ""RdpDomain""            TEXT;
            ALTER TABLE ""device_events"" ADD COLUMN IF NOT EXISTS ""EventId"" UUID NOT NULL DEFAULT gen_random_uuid();
            CREATE UNIQUE INDEX IF NOT EXISTS ""IX_device_events_EventId"" ON ""device_events"" (""EventId"");
            CREATE TABLE IF NOT EXISTS ""feature_flags"" (
                ""Id""         BIGSERIAL PRIMARY KEY,
                ""FeatureKey"" TEXT NOT NULL,
                ""Scope""      TEXT NOT NULL,
                ""ScopeId""    UUID NOT NULL,
                ""Enabled""    BOOLEAN NOT NULL,
                ""ConfigJson"" TEXT,
                ""UpdatedAt""  TIMESTAMPTZ NOT NULL DEFAULT now(),
                ""UpdatedBy""  TEXT
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ""IX_feature_flags_key_scope"" ON ""feature_flags"" (""FeatureKey"", ""Scope"", ""ScopeId"");
            CREATE INDEX IF NOT EXISTS ""IX_feature_flags_scope"" ON ""feature_flags"" (""Scope"", ""ScopeId"");

            CREATE TABLE IF NOT EXISTS ""contact_messages"" (
                ""Id""        BIGSERIAL PRIMARY KEY,
                ""Name""      TEXT NOT NULL,
                ""Email""     TEXT NOT NULL,
                ""Phone""     TEXT,
                ""Subject""   TEXT NOT NULL,
                ""Message""   TEXT NOT NULL,
                ""IsRead""    BOOLEAN NOT NULL DEFAULT FALSE,
                ""CreatedAt"" TIMESTAMPTZ NOT NULL DEFAULT now(),
                ""Ip""        TEXT
            );
            CREATE INDEX IF NOT EXISTS ""IX_contact_messages_created"" ON ""contact_messages"" (""CreatedAt"");
            CREATE INDEX IF NOT EXISTS ""IX_contact_messages_isread"" ON ""contact_messages"" (""IsRead"");
            SELECT setval(pg_get_serial_sequence('device_categories', 'Id'), COALESCE((SELECT MAX(""Id"") FROM device_categories), 1), true);
        ";
        await cmd.ExecuteNonQueryAsync();

        var existingCatNames = await db.DeviceCategories.Select(c => c.Name).ToListAsync();
        var categoriesToEnsure = new (string Name, string Icon, string Description)[]
        {
            ("USB Device",     "🔌", "Generic USB device"),
            ("Keyboard",       "⌨️", "Keyboard input device"),
            ("Mouse",          "🖱️", "Pointing device"),
            ("HID Device",     "🎮", "Human interface device"),
            ("Storage",        "💾", "Mass storage"),
            ("Optical Drive",  "💿", "CD/DVD drive"),
            ("Display",        "🖥️", "Monitor or display"),
            ("Audio",          "🔊", "Audio device"),
            ("Bluetooth",      "📶", "Bluetooth device"),
            ("Network",        "🌐", "Network interface"),
            ("Camera",         "📷", "Camera or scanner"),
            ("Printer",        "🖨️", "Printer"),
            ("Serial/COM Port","🔌", "Serial or COM port"),
            ("Input Device",   "🕹️", "Generic input"),
            ("Other",          "🔧", "Uncategorised"),
            ("UserSession",    "👤", "User login/logout/switch"),
            ("RemoteDesktop",  "🖥️", "Remote desktop session activity"),
        };
        foreach (var (name, icon, desc) in categoriesToEnsure)
        {
            if (!existingCatNames.Contains(name))
                db.DeviceCategories.Add(new DeviceCategoryEntity { Name = name, Icon = icon, Description = desc });
        }
        await db.SaveChangesAsync();

        foreach (var role in new[] { "SuperAdmin", "InstitutionAdmin", "Viewer" })
            if (!await roleMgr.RoleExistsAsync(role)) await roleMgr.CreateAsync(new IdentityRole(role));

        var adminPass = app.Configuration["SuperAdminPassword"];
        if (string.IsNullOrWhiteSpace(adminPass))
        {
            if (app.Environment.IsProduction())
                throw new InvalidOperationException("SuperAdminPassword must be configured in Production.");
            adminPass = "Admin@1234!";
        }
        if (await userMgr.FindByNameAsync("superadmin") == null)
        {
            var admin = new AppUser { UserName = "superadmin", Email = "admin@local", Role = "SuperAdmin" };
            var createRes = await userMgr.CreateAsync(admin, adminPass);
            if (!createRes.Succeeded)
            {
                var errs = string.Join("; ", createRes.Errors.Select(e => e.Description));
                throw new InvalidOperationException($"Failed to seed SuperAdmin user: {errs}");
            }
            var roleRes = await userMgr.AddToRoleAsync(admin, "SuperAdmin");
            if (!roleRes.Succeeded)
            {
                var errs = string.Join("; ", roleRes.Errors.Select(e => e.Description));
                throw new InvalidOperationException($"Failed to assign SuperAdmin role: {errs}");
            }
        }
    }

    app.UseForwardedHeaders();
    app.UseSerilogRequestLogging();
    if (app.Environment.IsDevelopment()) app.UseCors("Dev");
    app.UseRateLimiter();

    // Defense-in-depth: all /api/* endpoints are internal (called only by pm_web) and
    // must present a valid X-Internal-Key header before trusting any X-Actor* headers.
    app.Use(async (ctx, next) =>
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

    app.UseAuthentication();
    app.UseAuthorization();
    app.MapControllers();
    app.MapHub<MonitorHub>("/monitor");
    app.MapGet("/health", () => Results.Ok(new { status = "ok", ts = DateTime.UtcNow }));

    await app.RunAsync();
}
catch (Exception ex) { Log.Fatal(ex, "Server terminated"); return 1; }
finally { await Log.CloseAndFlushAsync(); }
return 0;
