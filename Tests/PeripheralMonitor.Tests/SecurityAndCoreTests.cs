using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PeripheralMonitor.Agent.Services;
using PeripheralMonitor.Server.Controllers;
using PeripheralMonitor.Server.Services;
using PeripheralMonitor.Shared.Models;
using PeripheralMonitor.Shared.Security;
using Xunit;

namespace PeripheralMonitor.Tests;

public sealed class SecurityAndCoreTests
{
    [Fact]
    public void Captcha_IsSingleUse_AndDoesNotEmbedPlaintextAnswer()
    {
        var svc = new CaptchaService();
        var challenge = svc.Generate();

        // Solve from the question text ("What is A + B?" or "What is A × B?")
        var m = Regex.Match(challenge.Question, @"(\d+)\s*([+×])\s*(\d+)");
        Assert.True(m.Success, $"Unexpected question format: {challenge.Question}");
        int a = int.Parse(m.Groups[1].Value);
        int b = int.Parse(m.Groups[3].Value);
        int answer = m.Groups[2].Value == "+" ? a + b : a * b;

        // Token must be opaque (no '.' payload|expiry format)
        Assert.DoesNotContain(".", challenge.Token);

        // First valid attempt succeeds
        Assert.True(svc.Validate(challenge.Token, answer.ToString()));

        // Replay of the exact same token must fail
        Assert.False(svc.Validate(challenge.Token, answer.ToString()));

        // Wrong answer also burns the token so brute force fails
        var c2 = svc.Generate();
        Assert.False(svc.Validate(c2.Token, "999999"));
        var m2 = Regex.Match(c2.Question, @"(\d+)\s*([+×])\s*(\d+)");
        int a2 = int.Parse(m2.Groups[1].Value);
        int b2 = int.Parse(m2.Groups[3].Value);
        int ans2 = m2.Groups[2].Value == "+" ? a2 + b2 : a2 * b2;
        Assert.False(svc.Validate(c2.Token, ans2.ToString()));
    }

    [Fact]
    public void CredentialEncryption_AesGcmRoundTrip_TamperDetection_AndLegacyCbcCompat()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GuacamoleSecret"] = "super-strong-test-secret-at-least-32-chars!"
            })
            .Build();
        CredentialEncryption.Configure(cfg, isProduction: true);

        var c1 = CredentialEncryption.Encrypt("P@ssw0rd!123");
        var c2 = CredentialEncryption.Encrypt("P@ssw0rd!123");
        Assert.StartsWith("v2:", c1);
        Assert.NotEqual(c1, c2); // unique random nonce per encryption
        Assert.Equal("P@ssw0rd!123", CredentialEncryption.Decrypt(c1));
        Assert.Equal("P@ssw0rd!123", CredentialEncryption.Decrypt(c2));

        // Tamper with ciphertext -> GCM authentication tag must reject it
        var raw = Convert.FromBase64String(c1[3..]);
        raw[^1] ^= 0xFF;
        var tampered = "v2:" + Convert.ToBase64String(raw);
        Assert.ThrowsAny<CryptographicException>(() => CredentialEncryption.Decrypt(tampered));

        // Legacy AES-CBC payload encrypted with the same SHA256(secret) still decrypts
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("super-strong-test-secret-at-least-32-chars!"));
        using var aes = Aes.Create();
        aes.Key = key;
        aes.GenerateIV();
        using var enc = aes.CreateEncryptor();
        var plainBytes = Encoding.UTF8.GetBytes("legacy-rdp-pass");
        var legacyCipher = enc.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
        var legacyCombined = new byte[16 + legacyCipher.Length];
        aes.IV.CopyTo(legacyCombined, 0);
        legacyCipher.CopyTo(legacyCombined, 16);
        Assert.Equal("legacy-rdp-pass", CredentialEncryption.Decrypt(Convert.ToBase64String(legacyCombined)));
    }

    [Fact]
    public async Task AgentConnectionRegistry_ReconnectDoesNotEvictLiveConnection_AndBindsResultsToAgent()
    {
        var reg = new AgentConnectionRegistry();
        var agentA = Guid.NewGuid();
        var agentB = Guid.NewGuid();

        reg.Register(agentA, "conn-1");
        reg.Register(agentA, "conn-2"); // agent reconnected before conn-1 disconnected

        // Delayed disconnect of old conn-1 must NOT evict active conn-2
        reg.Unregister("conn-1");
        Assert.True(reg.IsOnline(agentA));
        Assert.Equal("conn-2", reg.GetConnectionId(agentA));

        // Unregistering active conn-2 marks agent offline
        reg.Unregister("conn-2");
        Assert.False(reg.IsOnline(agentA));

        // Pending result must ignore spoofed response from agentB and accept only agentA
        var waitTask = reg.WaitForResult(
            "cmd-1", agentA, TimeSpan.FromSeconds(5),
            () => new AgentCommandResult("cmd-1", false, "timeout"));

        Assert.False(reg.CompleteResult("cmd-1", agentB, new AgentCommandResult("cmd-1", true, "spoofed")));
        Assert.True(reg.CompleteResult("cmd-1", agentA, new AgentCommandResult("cmd-1", true, "authentic")));

        var res = await waitTask;
        Assert.True(res.Success);
        Assert.Equal("authentic", res.Message);
    }

    [Fact]
    public async Task FileShareService_BlocksTraversalDrivePrefixAdsAndReservedNames()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pm-test-share-" + Guid.NewGuid().ToString("N"));
        try
        {
            var svc = new FileShareService(NullLogger<FileShareService>.Instance, dir);

            string[] badNames =
            [
                "", " ", ".", "..", "../secret.txt", "..\\secret.txt",
                "sub/file.txt", "sub\\file.txt", "D:escape.txt", "file.txt:ads",
                "CON", "NUL.txt", "COM1", "LPT9.log"
            ];
            foreach (var bad in badNames)
            {
                Assert.False(svc.TryResolvePath(bad, out _, out _), $"Expected '{bad}' to be rejected");
            }

            // Valid file push/pull/list/delete round-trip
            var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("hello-world"));
            var save = await svc.SaveFileAsync(new FilePushRequest("c1", "report..v1.txt", payload));
            Assert.True(save.Success, save.Message);

            var list = svc.ListFiles("c2");
            Assert.True(list.Success);
            Assert.Contains(list.Files!, f => f.Name == "report..v1.txt");

            var pull = await svc.ReadFileAsync(new FilePullRequest("c3", "report..v1.txt"));
            Assert.True(pull.Success);
            Assert.Equal("hello-world", Encoding.UTF8.GetString(Convert.FromBase64String(pull.Base64Content!)));

            var del = svc.DeleteFile(new FileDeleteRequest("c4", "report..v1.txt"));
            Assert.True(del.Success);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AppControlEnforcer_RespectsProtectedProcessesAllowListAndNullLists()
    {
        using var enforcer = new AppControlEnforcer(NullLogger.Instance);
        enforcer.Apply(new AppControlPolicy
        {
            Enabled = true,
            BlockedExtensions = [".exe"],
            BlockedNamePatterns = ["steam"],
            AllowedNamePatterns = ["vscode"],
            BlockInstallers = true
        });

        // Protected OS/agent processes are never blocked even when .exe is blocked
        Assert.False(enforcer.IsBlocked(@"C:\PeripheralMonitor\PeripheralMonitor.Agent.exe"));
        Assert.False(enforcer.IsBlocked(@"C:\Windows\System32\svchost.exe"));
        Assert.False(enforcer.IsBlocked("/usr/sbin/sshd"));

        // Allow list overrides block
        Assert.False(enforcer.IsBlocked(@"C:\Program Files\VSCode\vscode.exe"));

        // Disallowed user app is blocked
        Assert.True(enforcer.IsBlocked(@"C:\Games\steam.exe"));

        // Null lists from malformed JSON do not throw
        enforcer.Apply(new AppControlPolicy
        {
            Enabled = true,
            BlockedExtensions = null!,
            BlockedNamePatterns = null!,
            AllowedNamePatterns = null!,
            BlockInstallers = false
        });
        Assert.False(enforcer.IsBlocked(@"C:\Games\notepad.exe"));

        // Disabled policy blocks nothing
        enforcer.Apply(new AppControlPolicy { Enabled = false, BlockedExtensions = [".exe"] });
        Assert.False(enforcer.IsBlocked(@"C:\Games\steam.exe"));
    }

    [Fact]
    public void EventStore_PersistsAndTrimsDeliveredEvents()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pm-test-store-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new EventStore(NullLogger.Instance, dir);
            var e1 = store.Record(new DeviceChangedPayload("PC1", Guid.NewGuid(), "Connected", "USB\\1", "Mouse", "Mouse", "OK", DateTime.UtcNow));
            var e2 = store.Record(new DeviceChangedPayload("PC1", Guid.NewGuid(), "Disconnected", "USB\\2", "Keyboard", "Keyboard", "OK", DateTime.UtcNow));

            Assert.NotEqual(Guid.Empty, e1.EventId);
            Assert.NotEqual(Guid.Empty, e2.EventId);
            Assert.Equal(2, store.PendingCount());

            store.MarkDelivered([e1.EventId]);
            var remaining = store.GetPending();
            Assert.Single(remaining);
            Assert.Equal(e2.EventId, remaining[0].EventId);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void InstallerConfigTrailer_RoundTripAndStripLength()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "pm-test-exe-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            var fakeExe = Encoding.UTF8.GetBytes("MZ-FAKE-EXECUTABLE-PAYLOAD-BYTES");
            var cfg = new InstallerConfig("https://monitorhubs.net/monitor", "jwt.token.value");
            var trailer = InstallerConfigTrailer.Build(cfg);

            using (var fs = File.Create(tmp))
            {
                fs.Write(fakeExe);
                fs.Write(trailer);
            }

            var read = InstallerConfigTrailer.TryRead(tmp);
            Assert.NotNull(read);
            Assert.Equal(cfg.SignalRUrl, read!.SignalRUrl);
            Assert.Equal(cfg.JwtToken, read.JwtToken);
            Assert.Equal(fakeExe.Length, InstallerConfigTrailer.GetExeLengthWithoutTrailer(tmp));
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void CallerCtx_FailsClosedForNonSuperAdminWithoutInstitution()
    {
        var super = new CallerCtx("superadmin", "SuperAdmin", null, "1.2.3.4");
        Assert.True(super.IsSuperAdmin);
        Assert.True(super.HasValidScope);
        Assert.Null(super.Scope);

        var orphanViewer = new CallerCtx("unknown", "Viewer", null, "1.2.3.4");
        Assert.False(orphanViewer.IsSuperAdmin);
        Assert.False(orphanViewer.HasValidScope);

        var instId = Guid.NewGuid();
        var admin = new CallerCtx("admin1", "InstitutionAdmin", instId, "1.2.3.4");
        Assert.True(admin.HasValidScope);
        Assert.Equal(instId, admin.Scope);
    }

    [Fact]
    public void TunnelClient_EnforcesPlatformPortAllowlist()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.True(TunnelClient.IsAllowedPort(3389));
            Assert.False(TunnelClient.IsAllowedPort(5900));
            Assert.False(TunnelClient.IsAllowedPort(5432));
            Assert.False(TunnelClient.IsAllowedPort(8080));
        }
        else
        {
            Assert.True(TunnelClient.IsAllowedPort(5900));
            Assert.True(TunnelClient.IsAllowedPort(22));
            Assert.False(TunnelClient.IsAllowedPort(3389));
            Assert.False(TunnelClient.IsAllowedPort(5432));
        }
    }

    [Fact]
    public void InternalKeyAndJwtHelper_ValidateCorrectly()
    {
        Assert.True(InternalKeyAuthenticationHandler.IsValidKey("secret-key-123", "secret-key-123"));
        Assert.False(InternalKeyAuthenticationHandler.IsValidKey("wrong-key", "secret-key-123"));
        Assert.False(InternalKeyAuthenticationHandler.IsValidKey(null, "secret-key-123"));

        var instId = Guid.NewGuid();
        const string secret = "unit-test-jwt-secret-key-at-least-32-chars!";
        var token = JwtHelper.GenerateAgentToken("PC-01", "AA:BB:CC:DD:EE:FF", instId, secret);
        var principal = JwtHelper.ValidateToken(token, secret);
        Assert.NotNull(principal);
        Assert.Equal(instId, JwtHelper.GetInstitutionId(principal!));
        Assert.Null(JwtHelper.ValidateToken(token, "completely-different-secret-key-at-least-32!"));
    }

    [Fact]
    public void DataProtectionXmlEncryptor_RoundTripsAndRejectsTampering()
    {
        const string secret = "dp-xml-test-secret-key-at-least-32-chars!";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["InternalApiKey"] = secret })
            .Build();
        var sp = new ServiceCollection().AddSingleton<IConfiguration>(config).BuildServiceProvider();

        var encryptor = new AesGcmXmlEncryptor(secret);
        var decryptor = new AesGcmXmlDecryptor(sp);

        var original = new XElement("masterKey", new XElement("value", "secret-ring-material"));
        var encrypted = encryptor.Encrypt(original);
        Assert.Equal(typeof(AesGcmXmlDecryptor), encrypted.DecryptorType);
        Assert.DoesNotContain("secret-ring-material", encrypted.EncryptedElement.ToString());

        var roundTripped = decryptor.Decrypt(encrypted.EncryptedElement);
        Assert.Equal(original.ToString(SaveOptions.DisableFormatting), roundTripped.ToString(SaveOptions.DisableFormatting));

        // Flip a byte in the encrypted payload -> GCM auth tag must reject it
        var valueEl = encrypted.EncryptedElement.Element("value")!;
        var raw = Convert.FromBase64String(valueEl.Value);
        raw[^1] ^= 0xFF;
        valueEl.Value = Convert.ToBase64String(raw);
        Assert.ThrowsAny<CryptographicException>(() => decryptor.Decrypt(encrypted.EncryptedElement));
    }

    [Fact]
    public void SecurityAuditAnalyzer_ClassifiesPortsAndComputesScoreCorrectly()
    {
        var loopback = SecurityAuditAnalyzer.ClassifyPort("TCP", "127.0.0.1", 5432, 100, "postgres");
        Assert.Equal("Localhost", loopback.Exposure);
        Assert.Equal("Low", loopback.RiskLevel);
        Assert.Equal("Safe (Local Only)", loopback.Recommendation);

        var smb = SecurityAuditAnalyzer.ClassifyPort("TCP", "0.0.0.0", 445, 4, "System");
        Assert.Equal("Network", smb.Exposure);
        Assert.Equal("Critical", smb.RiskLevel);
        Assert.Equal("Close", smb.Recommendation);

        var rdp = SecurityAuditAnalyzer.ClassifyPort("TCP", "0.0.0.0", 3389, 900, "svchost");
        Assert.Equal("High", rdp.RiskLevel);
        Assert.Equal("Close", rdp.Recommendation);

        var dev = SecurityAuditAnalyzer.ClassifyPort("TCP", "0.0.0.0", 8080, 1234, "node");
        Assert.Equal("Medium", dev.RiskLevel);
        Assert.Equal("Restrict to Localhost", dev.Recommendation);

        var perfectScore = SecurityAuditAnalyzer.ComputeSecurityScore(
            [new SecurityCheckItem { Status = "Pass" }],
            [loopback],
            outdatedSoftwareCount: 0);
        Assert.Equal(100, perfectScore);

        var degradedScore = SecurityAuditAnalyzer.ComputeSecurityScore(
            [new SecurityCheckItem { Status = "Fail" }, new SecurityCheckItem { Status = "Warn" }],
            [smb, rdp],
            outdatedSoftwareCount: 3);
        Assert.InRange(degradedScore, 40, 75);
    }

    [Fact]
    public void SystemAuditService_ParsesWingetAndNetstat_AndRunsLiveLocalAudit()
    {
        var sampleWinget = """
            Name                        Id                        Version   Available Source
            --------------------------------------------------------------------------------
            Google Chrome               Google.Chrome             120.0.1   131.0.2   winget
            Git                         Git.Git                   2.44.0    2.47.1    winget
            2 upgrades available.
            """;
        var upgrades = SystemAuditService.ParseWingetUpgrades(sampleWinget);
        Assert.Equal(2, upgrades.Count);
        Assert.Equal(("Google Chrome", "120.0.1", "131.0.2"), upgrades[0]);
        Assert.Equal(("Git", "2.44.0", "2.47.1"), upgrades[1]);

        var sampleNetstat = """
              Proto  Local Address          Foreign Address        State           PID
              TCP    0.0.0.0:445            0.0.0.0:0              LISTENING       4
              TCP    127.0.0.1:5432         0.0.0.0:0              LISTENING       4200
              TCP    192.168.1.5:50000      1.1.1.1:443            ESTABLISHED     999
              UDP    0.0.0.0:5355           *:*                                    1200
            """;
        var ports = SystemAuditService.ParseWindowsNetstat(sampleNetstat, pid => pid == 4 ? "System" : $"proc-{pid}");
        Assert.Equal(3, ports.Count); // ESTABLISHED skipped
        Assert.Contains(ports, p => p.Port == 445 && p.RiskLevel == "Critical");
        Assert.Contains(ports, p => p.Port == 5432 && p.Exposure == "Localhost");
        Assert.Contains(ports, p => p.Port == 5355 && p.Protocol == "UDP" && p.RiskLevel == "High");
    }

    [Fact]
    public async Task SystemAuditService_LiveAuditCompletesWithRealInventoryAndChecks()
    {
        var svc = new SystemAuditService(NullLogger<SystemAuditService>.Instance);
        var report = await svc.RunAuditAsync("test-cmd-1");
        Assert.True(report.Success, report.Message);
        Assert.NotEmpty(report.MachineName);
        Assert.InRange(report.SecurityScore, 0, 100);
        Assert.NotEmpty(report.SecurityChecks);
        Assert.NotEmpty(report.OpenPorts);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("C:\\", report.TargetDrive);
            Assert.True(report.TotalSoftwareCount > 0, "Expected installed Windows software to be inventoried.");
        }
    }
}
