using PeripheralMonitor.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;
using Serilog.Events;

Log.Logger = new LoggerConfiguration().MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .WriteTo.Console().CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog((ctx, svc, cfg) =>
        cfg.ReadFrom.Configuration(ctx.Configuration).ReadFrom.Services(svc)
           .Enrich.FromLogContext().Enrich.WithMachineName().Enrich.WithProperty("Application", "Web")
           .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
           .WriteTo.Seq(ctx.Configuration["Seq:Url"] ?? "http://seq:5341"));

    builder.Services.AddRazorComponents().AddInteractiveServerComponents();
    builder.Services.AddControllersWithViews();
    builder.Services.AddHttpContextAccessor();

    // Behind the Caddy reverse proxy, TLS is terminated at Caddy and requests reach
    // this container over HTTP. Honour X-Forwarded-Proto/-For so the app knows the
    // original request was HTTPS (correct scheme for redirects + Secure cookies).
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        // Only Caddy (on the internal Docker network) fronts this app; clear the
        // default localhost-only restriction so the forwarded headers are honoured.
        o.KnownIPNetworks.Clear();
        o.KnownProxies.Clear();
    });

    var dpBuilder = builder.Services.AddDataProtection()
        .SetApplicationName("PeripheralMonitor.Web");
    var keyDir = builder.Configuration["DataProtection:KeyDirectory"];
    if (!string.IsNullOrWhiteSpace(keyDir))
    {
        Directory.CreateDirectory(keyDir);
        dpBuilder.PersistKeysToFileSystem(new DirectoryInfo(keyDir));
    }
    builder.Services.AddOptions<KeyManagementOptions>()
        .Configure<IConfiguration>((o, cfg) =>
        {
            var dpSecret = cfg["InternalApiKey"];
            if (!string.IsNullOrWhiteSpace(dpSecret))
                o.XmlEncryptor = new AesGcmXmlEncryptor(dpSecret);
        });

    builder.Services.AddAuthentication("Cookies")
        .AddCookie("Cookies", o =>
        {
            o.LoginPath = "/login";
            o.ExpireTimeSpan = TimeSpan.FromHours(8);
            // Cookie is Secure whenever the request is HTTPS (always, in production
            // behind Caddy), but still works over plain HTTP in local/dev.
            o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            o.Cookie.SameSite = SameSiteMode.Lax;
        });
    builder.Services.AddAuthorization();
    builder.Services.AddCascadingAuthenticationState();

    builder.Services.AddHttpClient<ServerApiClient>((sp, c) =>
    {
        var serverUrl = sp.GetRequiredService<IConfiguration>()["ServerApiUrl"] ?? "http://server:5000";
        c.BaseAddress = new Uri(serverUrl);
    });
    builder.Services.AddScoped<RealtimeService>();
    builder.Services.AddScoped<TimeZoneService>();

    var app = builder.Build();

    // Must run before auth/redirect middleware so the correct scheme is applied.
    app.UseForwardedHeaders();
    app.UseSerilogRequestLogging();
    // Unknown URLs: keep the 404 status but show the friendly not-found page
    app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
    app.UseStaticFiles();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseAntiforgery();
    app.MapControllers();
    app.MapGet("/health", () => Results.Ok(new { status = "ok", ts = DateTime.UtcNow }));

    // ── Search engines: robots.txt + sitemap.xml, built from the public URL ──
    var site = SiteUrl.Base(app.Configuration);
    var lastMod = File.GetLastWriteTimeUtc(typeof(Program).Assembly.Location).ToString("yyyy-MM-dd");
    string[] getHead = ["GET", "HEAD"];
    app.MapMethods("/robots.txt", getHead, () => Results.Text(
        $"""
        User-agent: *
        Allow: /
        Disallow: /api/
        Disallow: /auth/
        Disallow: /monitor
        Disallow: /remote/
        Disallow: /seq/
        Disallow: /_blazor

        Sitemap: {site}/sitemap.xml

        """, "text/plain; charset=utf-8"));
    app.MapMethods("/sitemap.xml", getHead, () => Results.Text(
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
          <url><loc>{site}/</loc><lastmod>{lastMod}</lastmod><changefreq>weekly</changefreq><priority>1.0</priority></url>
          <url><loc>{site}/demo</loc><lastmod>{lastMod}</lastmod><changefreq>monthly</changefreq><priority>0.8</priority></url>
        </urlset>

        """, "application/xml; charset=utf-8"));
    app.MapRazorComponents<PeripheralMonitor.Web.Components.App>().AddInteractiveServerRenderMode();

    await app.RunAsync();
}
catch (Exception ex) { Log.Fatal(ex, "Web terminated"); return 1; }
finally { await Log.CloseAndFlushAsync(); }
return 0;
