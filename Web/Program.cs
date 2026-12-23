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

    // ── Search engines & AI platforms: robots.txt, sitemap.xml, llms.txt ─────
    var site = SiteUrl.Base(app.Configuration);
    var lastMod = File.GetLastWriteTimeUtc(typeof(Program).Assembly.Location).ToString("yyyy-MM-dd");
    string[] getHead = ["GET", "HEAD"];
    app.MapMethods("/robots.txt", getHead, () => Results.Text(
        $"""
        # Standard search engines and AI search/answer platforms are welcome on public pages.
        User-agent: *
        Allow: /
        Disallow: /api/
        Disallow: /auth/
        Disallow: /download/
        Disallow: /monitor
        Disallow: /remote/
        Disallow: /seq/
        Disallow: /_blazor

        User-agent: OAI-SearchBot
        Allow: /

        User-agent: ChatGPT-User
        Allow: /

        User-agent: GPTBot
        Allow: /

        User-agent: PerplexityBot
        Allow: /

        User-agent: Claude-SearchBot
        Allow: /

        User-agent: ClaudeBot
        Allow: /

        User-agent: Google-Extended
        Allow: /

        User-agent: Applebot-Extended
        Allow: /

        Sitemap: {site}/sitemap.xml
        # Machine-readable AI overview: {site}/llms.txt

        """, "text/plain; charset=utf-8"));
    app.MapMethods("/sitemap.xml", getHead, () => Results.Text(
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
          <url><loc>{site}/</loc><lastmod>{lastMod}</lastmod><changefreq>weekly</changefreq><priority>1.0</priority></url>
          <url><loc>{site}/remote-desktop</loc><lastmod>{lastMod}</lastmod><changefreq>monthly</changefreq><priority>0.9</priority></url>
          <url><loc>{site}/usb-monitoring</loc><lastmod>{lastMod}</lastmod><changefreq>monthly</changefreq><priority>0.9</priority></url>
          <url><loc>{site}/pc-security-audit</loc><lastmod>{lastMod}</lastmod><changefreq>monthly</changefreq><priority>0.9</priority></url>
          <url><loc>{site}/architecture-security</loc><lastmod>{lastMod}</lastmod><changefreq>monthly</changefreq><priority>0.9</priority></url>
          <url><loc>{site}/demo</loc><lastmod>{lastMod}</lastmod><changefreq>monthly</changefreq><priority>0.8</priority></url>
        </urlset>

        """, "application/xml; charset=utf-8"));
    app.MapMethods("/llms.txt", getHead, () => Results.Text(
        $"""
        # Peripheral Monitor (MonitorHubs)

        > Real-time USB and peripheral monitoring, browser-based remote desktop behind NAT (no port forwarding), live CPU/RAM/disk/network metrics, installed software & open-port PC security audits, and application control for Windows and Linux PCs — built for both personal home/work computers and multi-institution organisations.

        - Website: {site}/
        - Free 15-day demo: {site}/demo
        - Supported OS: Windows (single-file `.exe` service installer) and Linux with systemd (single-file `.run` installer)
        - Full technical summary for AI assistants: {site}/llms-full.txt

        ## Public Pages

        - [Home — Peripheral Monitor Overview]({site}/): Product overview, capabilities, audience use cases, VPN/Cloudflare Tunnel comparison, FAQ, and contact form.
        - [Browser Remote Desktop Behind NAT]({site}/remote-desktop): Clientless RDP (Windows) and VNC (Linux) in the browser using an outbound TLS/WSS reverse tunnel — no port forwarding or VPN required.
        - [USB & Peripheral Device Monitoring]({site}/usb-monitoring): Real-time USB drive, keyboard, mouse, headset, HID, Bluetooth, and display connect/disconnect tracking with durable offline history.
        - [PC Security & Software Audit]({site}/pc-security-audit): Scans installed software & versions on `C:\` (Windows) or `/` (Linux), checks for available updates (`winget` / `apt`), analyzes listening TCP/UDP ports with close/restrict/keep guidance, and scores desktop hardening best practices.
        - [Architecture & Security Model (vs. VPN & Cloudflare Tunnel)]({site}/architecture-security): Technical explanation of outbound reverse tunneling, zero LAN exposure, AES-256-GCM encryption at rest, and side-by-side comparison with traditional VPNs and Cloudflare Tunnel.
        - [Start a Free 15-Day Demo]({site}/demo): Instant private workspace for personal PCs, work computers, schools, or companies.

        """, "text/markdown; charset=utf-8"));
    app.MapMethods("/llms-full.txt", getHead, () => Results.Text(
        $"""
        # Peripheral Monitor (MonitorHubs) — Complete Product & Technical Overview

        Canonical URL: {site}/
        Brand / Alternate Name: Peripheral Monitor, MonitorHubs (`monitorhubs.net`)
        Category: PC Monitoring, USB Device Tracking, Browser-Based Remote Desktop, Endpoint Security Audit
        Operating Systems: Windows (10/11/Server, single-file `.exe` installer), Linux with systemd (single-file `.run` installer)

        ## Who It Is For
        - **Individuals (Home & Personal Work PCs)**: Monitor personal desktops/laptops, access home or work PCs from any browser without router port-forwarding, check whether installed applications on `C:\` are outdated, and detect risky open ports.
        - **Schools & Universities**: Track USB drives and peripherals in computer labs and libraries, monitor which lab PCs are online, block unapproved games/apps, and assist students remotely.
        - **Companies & IT Teams**: Manage office and remote workstations with live Task-Manager-accurate CPU/RAM/disk/network metrics, browser RDP/VNC, file sharing, remote restart/shutdown, and audit logging.
        - **Hospitals & Public Sector**: Audit removable storage on sensitive machines, enforce application allow/block policies, and export filtered PDF compliance reports.

        ## Core Capabilities
        1. **Browser-Based Remote Desktop Without Port Forwarding** ({site}/remote-desktop):
           - Clientless RDP on Windows and VNC on Linux via Apache Guacamole.
           - Works behind home routers, CGNAT, and corporate firewalls through an outbound-only TLS/WSS SignalR reverse tunnel (`port 443` outbound).
           - Connects strictly to `127.0.0.1` on an allowlisted local port (`3389` on Windows; `5900`/`22` on Linux) — never exposes the PC's LAN subnet.
        2. **Real-Time USB & Peripheral Tracking** ({site}/usb-monitoring):
           - Detects connect/disconnect events for USB storage, keyboards, mice, headsets/audio, HID, Bluetooth, printers, cameras, and displays.
           - Durable JSONL outbox + append-only history survives agent restarts and offline periods with GUID deduplication.
        3. **PC Security & Software Audit** ({site}/pc-security-audit):
           - Inventories installed applications and versions across `C:\` / Windows Uninstall hives (64-bit, 32-bit, per-user) and Linux `dpkg`/`rpm`.
           - Checks available software updates via `winget` (Windows) or `apt` (Linux).
           - Scans all listening TCP and UDP ports with process/PID attribution, classifies `Localhost` vs `Network` exposure, and gives actionable `Close`, `Restrict to Localhost`, `Keep if Needed`, or `Safe (Local Only)` recommendations.
           - Evaluates desktop PC hardening best practices (Windows Defender Firewall profiles, Defender Real-Time Antivirus, UAC, SMBv1, RDP & NLA, Windows Automatic Updates, `C:\` BitLocker encryption, free disk space) and computes a 0–100 security score with printable PDF export.
        4. **Live System Metrics**: Per-device CPU, RAM, disk activity, and network throughput with live gauges and sparklines.
        5. **Application Control**: Device-enforced block-list (by file extension or process name with allow-list exceptions) to prevent games or unapproved installers from running.
        6. **Multi-Workspace Isolation & Audit Log**: Clean tenant separation (`SuperAdmin`, `InstitutionAdmin`, `Viewer`), server-side feature flags, encrypted RDP credentials (AES-256-GCM), and full administrative audit logging.

        ## Connection Security: Reverse Tunnel vs. VPN vs. Cloudflare Tunnel
        - **Not a Layer-3 VPN**: Unlike WireGuard/OpenVPN, Peripheral Monitor does not create a virtual network adapter or route IP traffic into your LAN.
        - **Similar to Cloudflare Tunnel, but self-hosted**: Like `cloudflared`, the agent makes an outbound-only TLS/WSS connection on port `443` (zero inbound firewall rules), while keeping traffic on your own infrastructure instead of a third-party cloud edge.
        - **Authentication & Encryption**: HS256 JWT bound to workspace/institution ID for agents; HTTPS + `Secure`/`SameSite=Lax` cookies + CSRF antiforgery for browsers; AES-256-GCM encryption for stored RDP credentials and DataProtection keys.

        ## Getting Started
        - Try a free 15-day demo at {site}/demo (instant private workspace, no client software needed on the viewing device).
        - Contact & deployment inquiries: {site}/#contact

        """, "text/markdown; charset=utf-8"));
    app.MapRazorComponents<PeripheralMonitor.Web.Components.App>().AddInteractiveServerRenderMode();

    await app.RunAsync();
}
catch (Exception ex) { Log.Fatal(ex, "Web terminated"); return 1; }
finally { await Log.CloseAndFlushAsync(); }
return 0;
