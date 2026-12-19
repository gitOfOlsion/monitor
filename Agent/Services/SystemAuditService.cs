using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PeripheralMonitor.Shared.Models;
using PeripheralMonitor.Shared.Security;

namespace PeripheralMonitor.Agent.Services;

/// <summary>
/// Audits the local PC for installed software & update availability (focusing on C:\ on Windows),
/// listening TCP/UDP ports with security risk recommendations, and desktop security best practices.
/// </summary>
public sealed class SystemAuditService
{
    private readonly ILogger<SystemAuditService> _log;

    public SystemAuditService(ILogger<SystemAuditService> log) => _log = log;

    public async Task<SystemAuditReport> RunAuditAsync(string commandId, CancellationToken ct = default)
    {
        var report = new SystemAuditReport
        {
            CommandId = commandId,
            Success = true,
            MachineName = Environment.MachineName,
            OsDescription = RuntimeInformation.OSDescription,
            TargetDrive = OperatingSystem.IsWindows() ? "C:\\" : "/",
            ScannedAtUtc = DateTime.UtcNow,
        };

        try
        {
            // 1. Disk space on target system partition
            PopulateDriveInfo(report);

            // 2 & 3. Run software inventory/updates and open-port scan concurrently
            var portsTask = OperatingSystem.IsWindows()
                ? ScanWindowsPortsAsync(ct)
                : ScanLinuxPortsAsync(ct);

            if (OperatingSystem.IsWindows())
            {
                report.Software = ReadWindowsInstalledSoftware();
                var (checkedOk, note) = await EnrichWindowsUpdatesAsync(report.Software, ct);
                report.UpdateCheckPerformed = checkedOk;
                report.UpdateCheckNote = note;
            }
            else
            {
                report.Software = await ReadLinuxInstalledSoftwareAsync(ct);
                var (checkedOk, note) = await EnrichLinuxUpdatesAsync(report.Software, ct);
                report.UpdateCheckPerformed = checkedOk;
                report.UpdateCheckNote = note;
            }

            report.Software = report.Software
                .OrderByDescending(s => s.IsOutdated)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            report.TotalSoftwareCount = report.Software.Count;
            report.OutdatedSoftwareCount = report.Software.Count(s => s.IsOutdated);

            report.OpenPorts = await portsTask;

            report.OpenPorts = report.OpenPorts
                .OrderBy(p => RiskOrder(p.RiskLevel))
                .ThenBy(p => p.Exposure == "Network" ? 0 : 1)
                .ThenBy(p => p.Port)
                .ToList();

            report.NetworkExposedPorts = report.OpenPorts.Count(p => p.Exposure == "Network");
            report.RiskyOpenPorts = report.OpenPorts.Count(p =>
                p.Exposure == "Network" && p.RiskLevel is "Critical" or "High");

            // 4. Desktop PC security best-practice checks
            report.SecurityChecks = OperatingSystem.IsWindows()
                ? await RunWindowsSecurityChecksAsync(report, ct)
                : await RunLinuxSecurityChecksAsync(report, ct);

            // 5. Overall security score
            report.SecurityScore = SecurityAuditAnalyzer.ComputeSecurityScore(
                report.SecurityChecks, report.OpenPorts, report.OutdatedSoftwareCount);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "System audit failed");
            report.Success = false;
            report.Message = $"Audit error: {ex.Message}";
        }

        return report;
    }

    private static int RiskOrder(string risk) => risk switch
    {
        "Critical" => 0,
        "High" => 1,
        "Medium" => 2,
        "Low" => 3,
        _ => 4
    };

    private static void PopulateDriveInfo(SystemAuditReport report)
    {
        try
        {
            var root = OperatingSystem.IsWindows() ? "C:\\" : "/";
            var di = new DriveInfo(root);
            if (di.IsReady)
            {
                report.DriveTotalGb = di.TotalSize / (1024L * 1024 * 1024);
                report.DriveFreeGb = di.AvailableFreeSpace / (1024L * 1024 * 1024);
            }
        }
        catch { /* drive info optional */ }
    }

    // ── Windows Installed Software ──────────────────────────────────────────

    [SupportedOSPlatform("windows")]
    private List<InstalledSoftwareItem> ReadWindowsInstalledSoftware()
    {
        var seen = new Dictionary<string, InstalledSoftwareItem>(StringComparer.OrdinalIgnoreCase);

        void ScanHive(RegistryKey root, string subPath)
        {
            try
            {
                using var key = root.OpenSubKey(subPath);
                if (key == null) return;
                foreach (var name in key.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = key.OpenSubKey(name);
                        if (appKey == null) continue;
                        if (Convert.ToInt32(appKey.GetValue("SystemComponent") ?? 0) == 1) continue;
                        if (appKey.GetValue("ParentKeyName") != null) continue;

                        var displayName = (appKey.GetValue("DisplayName") as string)?.Trim();
                        if (string.IsNullOrWhiteSpace(displayName)) continue;

                        var version = (appKey.GetValue("DisplayVersion") as string)?.Trim() ?? "";
                        var publisher = (appKey.GetValue("Publisher") as string)?.Trim();
                        var installLoc = (appKey.GetValue("InstallLocation") as string)?.Trim();
                        var displayIcon = (appKey.GetValue("DisplayIcon") as string)?.Trim();
                        var uninstallStr = (appKey.GetValue("UninstallString") as string)?.Trim();
                        var installDate = FormatRegistryDate(appKey.GetValue("InstallDate") as string);

                        var drive = ExtractDriveLetter(installLoc)
                                    ?? ExtractDriveLetter(displayIcon)
                                    ?? ExtractDriveLetter(uninstallStr)
                                    ?? "C:\\";

                        var dedupeKey = $"{displayName}||{version}";
                        if (!seen.ContainsKey(dedupeKey))
                        {
                            seen[dedupeKey] = new InstalledSoftwareItem
                            {
                                Name = displayName,
                                Version = string.IsNullOrEmpty(version) ? "Unknown" : version,
                                Publisher = publisher,
                                InstallLocation = string.IsNullOrWhiteSpace(installLoc) ? null : installLoc,
                                InstallDrive = drive,
                                InstallDate = installDate,
                                Source = "Registry",
                            };
                        }
                    }
                    catch { /* skip inaccessible subkey */ }
                }
            }
            catch { /* skip inaccessible hive */ }
        }

        ScanHive(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
        ScanHive(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
        ScanHive(Registry.CurrentUser,  @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");

        // Also inspect loaded user profiles when running as LocalSystem Windows Service
        try
        {
            foreach (var sid in Registry.Users.GetSubKeyNames())
            {
                if (sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase) || sid.Length < 10)
                    continue;
                ScanHive(Registry.Users, $@"{sid}\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            }
        }
        catch { /* best effort */ }

        return seen.Values.ToList();
    }

    private static string? ExtractDriveLetter(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim().Trim('"', '\'');
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        return null;
    }

    private static string? FormatRegistryDate(string? yyyymmdd)
    {
        if (string.IsNullOrWhiteSpace(yyyymmdd)) return null;
        var s = yyyymmdd.Trim();
        if (s.Length == 8 && s.All(char.IsDigit))
            return $"{s[..4]}-{s[4..6]}-{s[6..8]}";
        return s;
    }

    [SupportedOSPlatform("windows")]
    private async Task<(bool Checked, string Note)> EnrichWindowsUpdatesAsync(
        List<InstalledSoftwareItem> software, CancellationToken ct)
    {
        var wingetPath = FindWingetPath();
        if (wingetPath == null)
            return (false, "winget (Windows Package Manager) was not found on this PC; update status could not be checked automatically.");

        var (ok, stdout, stderr) = await RunCommandAsync(
            wingetPath,
            "upgrade --source winget --accept-source-agreements --disable-interactivity",
            TimeSpan.FromSeconds(15),
            ct);

        if (!ok && string.IsNullOrWhiteSpace(stdout))
            return (false, $"winget update check did not complete ({stderr.Trim()}).");

        var upgrades = ParseWingetUpgrades(stdout);
        foreach (var (name, currentVer, availVer) in upgrades)
        {
            var match = software.FirstOrDefault(s =>
                s.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                s.Name.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                name.Contains(s.Name, StringComparison.OrdinalIgnoreCase));

            if (match != null)
            {
                match.IsOutdated = true;
                match.LatestVersion = availVer;
                if (match.Version == "Unknown" && !string.IsNullOrWhiteSpace(currentVer))
                    match.Version = currentVer;
            }
            else
            {
                software.Add(new InstalledSoftwareItem
                {
                    Name = name,
                    Version = string.IsNullOrWhiteSpace(currentVer) ? "Unknown" : currentVer,
                    LatestVersion = availVer,
                    IsOutdated = true,
                    InstallDrive = "C:\\",
                    Source = "Winget",
                });
            }
        }

        return (true, upgrades.Count == 0
            ? "Checked via winget — all tracked packages are up to date."
            : $"Checked via winget — {upgrades.Count} package update(s) available.");
    }

    [SupportedOSPlatform("windows")]
    private static string? FindWingetPath()
    {
        var candidates = new List<string> { "winget.exe" };
        try
        {
            var windowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            if (Directory.Exists(windowsApps))
            {
                foreach (var dir in Directory.GetDirectories(windowsApps, "Microsoft.DesktopAppInstaller_*"))
                {
                    var exe = Path.Combine(dir, "winget.exe");
                    if (File.Exists(exe)) candidates.Insert(0, exe);
                }
            }
        }
        catch { /* ignore access errors */ }

        foreach (var c in candidates)
        {
            if (c == "winget.exe")
            {
                // Verify via PATH
                var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var p in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        var full = Path.Combine(p.Trim(), "winget.exe");
                        if (File.Exists(full)) return full;
                    }
                    catch { }
                }
            }
            else if (File.Exists(c))
            {
                return c;
            }
        }
        return null;
    }

    internal static List<(string Name, string CurrentVersion, string AvailableVersion)> ParseWingetUpgrades(string stdout)
    {
        var results = new List<(string, string, string)>();
        if (string.IsNullOrWhiteSpace(stdout)) return results;

        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r'))
            .ToList();

        // Find the header row containing "Name", "Id", "Version", "Available"
        int headerIdx = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Contains("Name", StringComparison.Ordinal) &&
                lines[i].Contains("Version", StringComparison.Ordinal) &&
                lines[i].Contains("Available", StringComparison.Ordinal))
            {
                headerIdx = i;
                break;
            }
        }
        if (headerIdx < 0) return results;

        var header = lines[headerIdx];
        int idCol = header.IndexOf("Id", StringComparison.Ordinal);
        int verCol = header.IndexOf("Version", StringComparison.Ordinal);
        int availCol = header.IndexOf("Available", StringComparison.Ordinal);
        int srcCol = header.IndexOf("Source", StringComparison.Ordinal);
        if (idCol <= 0 || verCol <= idCol || availCol <= verCol) return results;

        for (int i = headerIdx + 2; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("---", StringComparison.Ordinal)) continue;
            if (line.Contains("upgrades available", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("package(s) have version numbers", StringComparison.OrdinalIgnoreCase))
                break;
            if (line.Length <= availCol) continue;

            var name = line[..Math.Min(idCol, line.Length)].Trim();
            var ver = line[verCol..Math.Min(availCol, line.Length)].Trim();
            var availEnd = srcCol > availCol ? Math.Min(srcCol, line.Length) : line.Length;
            var avail = line[availCol..availEnd].Trim();

            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(avail) &&
                !ver.Equals(avail, StringComparison.OrdinalIgnoreCase))
            {
                results.Add((name, ver, avail));
            }
        }

        return results;
    }

    // ── Windows Open Ports ──────────────────────────────────────────────────

    [SupportedOSPlatform("windows")]
    private async Task<List<OpenPortItem>> ScanWindowsPortsAsync(CancellationToken ct)
    {
        var (ok, stdout, _) = await RunCommandAsync("netstat.exe", "-ano", TimeSpan.FromSeconds(10), ct);
        if (!ok || string.IsNullOrWhiteSpace(stdout))
            return FallbackNativePorts();

        var pidCache = new Dictionary<int, string>();
        string ResolveProcess(int pid)
        {
            if (pidCache.TryGetValue(pid, out var cached)) return cached;
            var name = pid switch
            {
                0 => "System Idle",
                4 => "System",
                _ => TryGetProcessName(pid)
            };
            pidCache[pid] = name;
            return name;
        }

        return ParseWindowsNetstat(stdout, ResolveProcess);
    }

    internal static List<OpenPortItem> ParseWindowsNetstat(string stdout, Func<int, string> resolveProcess)
    {
        var results = new List<OpenPortItem>();
        var dedupe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;

            var proto = parts[0].ToUpperInvariant();
            if (proto == "TCP")
            {
                if (parts.Length < 5 || !parts[3].Equals("LISTENING", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!TrySplitHostPort(parts[1], out var addr, out var port)) continue;
                int.TryParse(parts[4], out var pid);
                var key = $"TCP|{addr}|{port}|{pid}";
                if (dedupe.Add(key))
                    results.Add(SecurityAuditAnalyzer.ClassifyPort("TCP", addr, port, pid, resolveProcess(pid)));
            }
            else if (proto == "UDP")
            {
                if (!TrySplitHostPort(parts[1], out var addr, out var port)) continue;
                int.TryParse(parts[^1], out var pid);
                var key = $"UDP|{addr}|{port}|{pid}";
                if (dedupe.Add(key))
                    results.Add(SecurityAuditAnalyzer.ClassifyPort("UDP", addr, port, pid, resolveProcess(pid)));
            }
        }

        return results;
    }

    private static bool TrySplitHostPort(string endpoint, out string addr, out int port)
    {
        addr = "";
        port = 0;
        var lastColon = endpoint.LastIndexOf(':');
        if (lastColon <= 0 || lastColon == endpoint.Length - 1) return false;
        addr = endpoint[..lastColon].Trim('[', ']');
        return int.TryParse(endpoint[(lastColon + 1)..], out port);
    }

    private static List<OpenPortItem> FallbackNativePorts()
    {
        var list = new List<OpenPortItem>();
        try
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            foreach (var ep in props.GetActiveTcpListeners())
                list.Add(SecurityAuditAnalyzer.ClassifyPort("TCP", ep.Address.ToString(), ep.Port, 0, "unknown"));
            foreach (var ep in props.GetActiveUdpListeners())
                list.Add(SecurityAuditAnalyzer.ClassifyPort("UDP", ep.Address.ToString(), ep.Port, 0, "unknown"));
        }
        catch { }
        return list;
    }

    private static string TryGetProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch { return $"pid:{pid}"; }
    }

    // ── Windows Security Best Practices ─────────────────────────────────────

    [SupportedOSPlatform("windows")]
    private async Task<List<SecurityCheckItem>> RunWindowsSecurityChecksAsync(SystemAuditReport report, CancellationToken ct)
    {
        var checks = new List<SecurityCheckItem>();

        // 1. Windows Defender Firewall (Domain / Private / Public)
        var profiles = new (string Name, string SubKey)[]
        {
            ("Domain",  @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\DomainProfile"),
            ("Private", @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\StandardProfile"),
            ("Public",  @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\PublicProfile"),
        };
        var disabledProfiles = new List<string>();
        foreach (var (name, subKey) in profiles)
        {
            var enabled = ReadDword(Registry.LocalMachine, subKey, "EnableFirewall", defaultVal: 1);
            if (enabled == 0) disabledProfiles.Add(name);
        }
        checks.Add(new SecurityCheckItem
        {
            Category = "Firewall",
            Title = "Windows Defender Firewall",
            Status = disabledProfiles.Count == 0 ? "Pass" : "Fail",
            CurrentValue = disabledProfiles.Count == 0
                ? "Enabled on Domain, Private & Public profiles"
                : $"Disabled on: {string.Join(", ", disabledProfiles)}",
            Recommendation = disabledProfiles.Count == 0
                ? "Keep all three firewall profiles enabled and block unsolicited inbound connections by default."
                : "Enable Windows Defender Firewall on all profiles immediately (Windows Security → Firewall & network protection)."
        });

        // 2. Microsoft Defender Antivirus real-time protection
        var rtDisabled = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows Defender\Real-Time Protection", "DisableRealtimeMonitoring", 0);
        var policyDisabled = ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows Defender", "DisableAntiSpyware", 0);
        var defenderOk = rtDisabled == 0 && policyDisabled == 0;
        checks.Add(new SecurityCheckItem
        {
            Category = "Endpoint Protection",
            Title = "Antivirus Real-Time Protection",
            Status = defenderOk ? "Pass" : "Fail",
            CurrentValue = defenderOk ? "Microsoft Defender real-time protection active" : "Real-time protection appears disabled",
            Recommendation = defenderOk
                ? "Keep real-time protection and cloud-delivered protection enabled."
                : "Re-enable Microsoft Defender (or verify a trusted third-party EDR/antivirus is active)."
        });

        // 3. User Account Control (UAC)
        var enableLua = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", 1);
        var consentAdmin = ReadDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 5);
        checks.Add(new SecurityCheckItem
        {
            Category = "Accounts & Policy",
            Title = "User Account Control (UAC)",
            Status = enableLua == 1 && consentAdmin > 0 ? "Pass" : (enableLua == 1 ? "Warn" : "Fail"),
            CurrentValue = enableLua == 0 ? "UAC Disabled (EnableLUA=0)"
                : consentAdmin == 0 ? "UAC enabled, but elevates admins silently without prompt"
                : "Enabled with elevation prompt",
            Recommendation = enableLua == 1 && consentAdmin > 0
                ? "UAC is configured properly; use a standard (non-admin) account for daily browsing when possible."
                : "Enable UAC (EnableLUA=1) and require prompt on secure desktop to stop silent malware elevation."
        });

        // 4. SMBv1 disabled
        var smb1 = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters", "SMB1", 0);
        checks.Add(new SecurityCheckItem
        {
            Category = "Network Exposure",
            Title = "Legacy SMBv1 Protocol",
            Status = smb1 == 0 ? "Pass" : "Fail",
            CurrentValue = smb1 == 0 ? "Disabled" : "Enabled (SMB1=1)",
            Recommendation = smb1 == 0
                ? "SMBv1 is disabled (protects against EternalBlue/WannaCry-class exploits)."
                : "Disable SMBv1 immediately via 'Disable-WindowsOptionalFeature -Online -FeatureName SMB1Protocol'."
        });

        // 5. Remote Desktop (RDP) & NLA
        var rdpDenied = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections", 1);
        var nla = ReadDword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication", 1);
        if (rdpDenied == 1)
        {
            checks.Add(new SecurityCheckItem
            {
                Category = "Remote Access",
                Title = "Remote Desktop (RDP) & NLA",
                Status = "Pass",
                CurrentValue = "RDP Disabled",
                Recommendation = "Good desktop posture — keep RDP off unless needed."
            });
        }
        else if (nla == 0)
        {
            checks.Add(new SecurityCheckItem
            {
                Category = "Remote Access",
                Title = "Remote Desktop (RDP) & NLA",
                Status = "Fail",
                CurrentValue = "RDP Enabled WITHOUT Network Level Authentication",
                Recommendation = "Enable NLA (UserAuthentication=1) immediately and block direct inbound port 3389 in the firewall (use Peripheral Monitor's reverse tunnel or a VPN)."
            });
        }
        else
        {
            checks.Add(new SecurityCheckItem
            {
                Category = "Remote Access",
                Title = "Remote Desktop (RDP) & NLA",
                Status = "Warn",
                CurrentValue = "RDP Enabled (NLA active)",
                Recommendation = "Ensure TCP 3389 is NOT forwarded from your router/WAN; restrict inbound 3389 in Windows Firewall to loopback/VPN and connect via Peripheral Monitor's reverse tunnel."
            });
        }

        // 6. Windows Automatic Updates
        var noAutoUpdate = ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", 0);
        checks.Add(new SecurityCheckItem
        {
            Category = "Updates",
            Title = "Windows Automatic Updates",
            Status = noAutoUpdate == 0 ? "Pass" : "Fail",
            CurrentValue = noAutoUpdate == 0 ? "Automatic updates allowed" : "Automatic updates disabled by policy",
            Recommendation = noAutoUpdate == 0
                ? "Keep automatic security updates enabled."
                : "Re-enable Windows Automatic Updates so OS security patches install promptly."
        });

        // 7. BitLocker / Device Encryption on C:\
        var (bdeOk, bdeOut, _) = await RunCommandAsync("manage-bde.exe", "-status C:", TimeSpan.FromSeconds(5), ct);
        if (bdeOk && !string.IsNullOrWhiteSpace(bdeOut))
        {
            var protectedOn = bdeOut.Contains("Protection On", StringComparison.OrdinalIgnoreCase);
            checks.Add(new SecurityCheckItem
            {
                Category = "Encryption",
                Title = "C:\\ Drive Encryption (BitLocker)",
                Status = protectedOn ? "Pass" : "Warn",
                CurrentValue = protectedOn ? "BitLocker protection ON" : "BitLocker protection OFF",
                Recommendation = protectedOn
                    ? "C:\\ partition is encrypted — back up your recovery key safely offline."
                    : "Enable BitLocker or Windows Device Encryption on C:\\ to protect personal/work files if the PC or drive is stolen."
            });
        }
        else
        {
            checks.Add(new SecurityCheckItem
            {
                Category = "Encryption",
                Title = "C:\\ Drive Encryption (BitLocker)",
                Status = "Info",
                CurrentValue = "Unable to query BitLocker status",
                Recommendation = "Verify Device Encryption / BitLocker in Windows Settings → Privacy & security."
            });
        }

        // 8. C:\ Partition Free Space
        AddCommonSummaryChecks(checks, report);
        return checks;
    }

    [SupportedOSPlatform("windows")]
    private static int ReadDword(RegistryKey root, string subKey, string valueName, int defaultVal)
    {
        try
        {
            using var k = root.OpenSubKey(subKey);
            var v = k?.GetValue(valueName);
            return v != null ? Convert.ToInt32(v) : defaultVal;
        }
        catch { return defaultVal; }
    }

    // ── Linux Scanners ──────────────────────────────────────────────────────

    private async Task<List<InstalledSoftwareItem>> ReadLinuxInstalledSoftwareAsync(CancellationToken ct)
    {
        var list = new List<InstalledSoftwareItem>();
        var (ok, stdout, _) = await RunCommandAsync("dpkg-query", "-W -f=${Package}\t${Version}\t${Maintainer}\n", TimeSpan.FromSeconds(10), ct);
        if (ok && !string.IsNullOrWhiteSpace(stdout))
        {
            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(500))
            {
                var p = line.Split('\t');
                if (p.Length >= 2)
                {
                    list.Add(new InstalledSoftwareItem
                    {
                        Name = p[0].Trim(),
                        Version = p[1].Trim(),
                        Publisher = p.Length >= 3 ? p[2].Trim() : null,
                        InstallDrive = "/",
                        Source = "Dpkg",
                    });
                }
            }
            return list;
        }

        var (rpmOk, rpmOut, _) = await RunCommandAsync("rpm", "-qa --qf %{NAME}\t%{VERSION}-%{RELEASE}\t%{VENDOR}\n", TimeSpan.FromSeconds(10), ct);
        if (rpmOk && !string.IsNullOrWhiteSpace(rpmOut))
        {
            foreach (var line in rpmOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(500))
            {
                var p = line.Split('\t');
                if (p.Length >= 2)
                {
                    list.Add(new InstalledSoftwareItem
                    {
                        Name = p[0].Trim(),
                        Version = p[1].Trim(),
                        Publisher = p.Length >= 3 ? p[2].Trim() : null,
                        InstallDrive = "/",
                        Source = "Rpm",
                    });
                }
            }
        }
        return list;
    }

    private async Task<(bool Checked, string Note)> EnrichLinuxUpdatesAsync(List<InstalledSoftwareItem> software, CancellationToken ct)
    {
        var (ok, stdout, _) = await RunCommandAsync("apt", "list --upgradable", TimeSpan.FromSeconds(15), ct);
        if (!ok || string.IsNullOrWhiteSpace(stdout))
            return (false, "Automatic package update check is available on apt-based systems.");

        int count = 0;
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Listing", StringComparison.OrdinalIgnoreCase)) continue;
            var slash = line.IndexOf('/');
            if (slash <= 0) continue;
            var pkg = line[..slash].Trim();
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var avail = parts.Length >= 2 ? parts[1].Trim() : "newer";
            count++;

            var match = software.FirstOrDefault(s => s.Name.Equals(pkg, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                match.IsOutdated = true;
                match.LatestVersion = avail;
            }
            else
            {
                software.Add(new InstalledSoftwareItem
                {
                    Name = pkg,
                    Version = "installed",
                    LatestVersion = avail,
                    IsOutdated = true,
                    InstallDrive = "/",
                    Source = "Dpkg",
                });
            }
        }
        return (true, count == 0 ? "Checked via apt — packages up to date." : $"Checked via apt — {count} package update(s) available.");
    }

    private async Task<List<OpenPortItem>> ScanLinuxPortsAsync(CancellationToken ct)
    {
        var (ok, stdout, _) = await RunCommandAsync("ss", "-tulnpH", TimeSpan.FromSeconds(8), ct);
        if (!ok || string.IsNullOrWhiteSpace(stdout))
            return FallbackNativePorts();

        var results = new List<OpenPortItem>();
        var dedupe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5) continue;
            var proto = parts[0].StartsWith("tcp", StringComparison.OrdinalIgnoreCase) ? "TCP" : "UDP";
            if (!TrySplitHostPort(parts[4], out var addr, out var port)) continue;
            if (addr == "*") addr = "0.0.0.0";

            var procName = "unknown";
            var pid = 0;
            if (parts.Length >= 7)
            {
                var pm = Regex.Match(parts[^1], @"\(""([^""]+)"",pid=(\d+)");
                if (pm.Success)
                {
                    procName = pm.Groups[1].Value;
                    int.TryParse(pm.Groups[2].Value, out pid);
                }
            }
            var key = $"{proto}|{addr}|{port}|{pid}";
            if (dedupe.Add(key))
                results.Add(SecurityAuditAnalyzer.ClassifyPort(proto, addr, port, pid, procName));
        }
        return results;
    }

    private async Task<List<SecurityCheckItem>> RunLinuxSecurityChecksAsync(SystemAuditReport report, CancellationToken ct)
    {
        var checks = new List<SecurityCheckItem>();

        var (ufwOk, ufwOut, _) = await RunCommandAsync("ufw", "status", TimeSpan.FromSeconds(5), ct);
        if (ufwOk && !string.IsNullOrWhiteSpace(ufwOut))
        {
            var active = ufwOut.Contains("Status: active", StringComparison.OrdinalIgnoreCase);
            checks.Add(new SecurityCheckItem
            {
                Category = "Firewall",
                Title = "Host Firewall (UFW)",
                Status = active ? "Pass" : "Fail",
                CurrentValue = active ? "UFW active" : "UFW inactive",
                Recommendation = active
                    ? "Keep default-deny inbound firewall rules active."
                    : "Enable UFW ('sudo ufw default deny incoming && sudo ufw enable')."
            });
        }

        if (File.Exists("/etc/ssh/sshd_config"))
        {
            try
            {
                var sshCfg = await File.ReadAllTextAsync("/etc/ssh/sshd_config", ct);
                var rootYes = Regex.IsMatch(sshCfg, @"^\s*PermitRootLogin\s+yes\b", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                checks.Add(new SecurityCheckItem
                {
                    Category = "Remote Access",
                    Title = "SSH Root Login",
                    Status = rootYes ? "Fail" : "Pass",
                    CurrentValue = rootYes ? "PermitRootLogin yes" : "Direct root SSH login not enabled",
                    Recommendation = rootYes
                        ? "Set 'PermitRootLogin no' in /etc/ssh/sshd_config and restart sshd."
                        : "Use SSH key authentication and disable password auth where possible."
                });
            }
            catch { }
        }

        AddCommonSummaryChecks(checks, report);
        return checks;
    }

    private static void AddCommonSummaryChecks(List<SecurityCheckItem> checks, SystemAuditReport report)
    {
        if (report.DriveTotalGb > 0)
        {
            var pctFree = (int)Math.Round(100.0 * report.DriveFreeGb / report.DriveTotalGb);
            var status = report.DriveFreeGb < 10 || pctFree < 10 ? "Fail"
                       : report.DriveFreeGb < 25 || pctFree < 15 ? "Warn" : "Pass";
            checks.Add(new SecurityCheckItem
            {
                Category = "Storage",
                Title = $"{report.TargetDrive} Partition Free Space",
                Status = status,
                CurrentValue = $"{report.DriveFreeGb} GB free of {report.DriveTotalGb} GB ({pctFree}%)",
                Recommendation = status == "Pass"
                    ? "Sufficient free disk space for OS & security updates."
                    : $"Free up space on {report.TargetDrive}; low free space prevents OS/antivirus updates and degrades stability."
            });
        }

        checks.Add(new SecurityCheckItem
        {
            Category = "Network Exposure",
            Title = "Risky Network-Exposed Ports",
            Status = report.RiskyOpenPorts == 0 ? "Pass" : (report.RiskyOpenPorts <= 2 ? "Warn" : "Fail"),
            CurrentValue = $"{report.RiskyOpenPorts} high/critical exposed port(s) out of {report.NetworkExposedPorts} network listener(s)",
            Recommendation = report.RiskyOpenPorts == 0
                ? "No critical or high-risk ports exposed on network interfaces."
                : "Review the Open Ports table below — close unused services or bind development/database ports to 127.0.0.1."
        });

        checks.Add(new SecurityCheckItem
        {
            Category = "Updates",
            Title = "Installed Software Currency",
            Status = !report.UpdateCheckPerformed ? "Info"
                   : report.OutdatedSoftwareCount == 0 ? "Pass"
                   : report.OutdatedSoftwareCount <= 3 ? "Warn" : "Fail",
            CurrentValue = !report.UpdateCheckPerformed
                ? $"{report.TotalSoftwareCount} apps inventoried (automatic update check unavailable)"
                : report.OutdatedSoftwareCount == 0
                    ? $"All checked apps up to date ({report.TotalSoftwareCount} inventoried)"
                    : $"{report.OutdatedSoftwareCount} outdated app(s) detected out of {report.TotalSoftwareCount}",
            Recommendation = !report.UpdateCheckPerformed
                ? (report.UpdateCheckNote ?? "Install winget or check application updates manually.")
                : report.OutdatedSoftwareCount == 0
                    ? "Keep applications updated regularly to patch known vulnerabilities."
                    : "Update outdated apps (on Windows run 'winget upgrade --all'; on Linux run 'sudo apt upgrade')."
        });
    }

    private static async Task<(bool Ok, string Stdout, string Stderr)> RunCommandAsync(
        string fileName, string args, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                }
            };
            if (!p.Start()) return (false, "", "Failed to start process");

            // Close stdin immediately so CLI tools (e.g. winget in Session 0) cannot hang on prompts.
            try { p.StandardInput.Close(); } catch { }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);

            var outTask = p.StandardOutput.ReadToEndAsync(cts.Token);
            var errTask = p.StandardError.ReadToEndAsync(cts.Token);

            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, "", "Timed out");
            }

            // Guard pipe drain in case a detached grandchild inherited stdout/stderr handles.
            string stdout = "", stderr = "";
            try
            {
                using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                stdout = await outTask.WaitAsync(drainCts.Token);
                stderr = await errTask.WaitAsync(drainCts.Token);
            }
            catch { /* use whatever completed before drain timeout */ }

            return (p.ExitCode == 0 || !string.IsNullOrWhiteSpace(stdout), stdout, stderr);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }
}
