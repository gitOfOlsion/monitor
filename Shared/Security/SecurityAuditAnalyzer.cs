using System.Net;
using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Shared.Security;

/// <summary>
/// Pure desktop-PC security heuristics for evaluating listening ports and computing
/// an overall security score from hardening checks, port exposure, and software currency.
/// </summary>
public static class SecurityAuditAnalyzer
{
    public static bool IsLoopbackAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        var clean = address.Trim().Trim('[', ']');
        var pct = clean.IndexOf('%');
        if (pct > 0) clean = clean[..pct];
        if (clean.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(clean, out var ip))
            return IPAddress.IsLoopback(ip);
        return clean.StartsWith("127.", StringComparison.Ordinal) || clean == "::1";
    }

    public static OpenPortItem ClassifyPort(
        string protocol, string localAddress, int port, int processId, string processName)
    {
        var proto = protocol.ToUpperInvariant();
        var isLocal = IsLoopbackAddress(localAddress);
        var exposure = isLocal ? "Localhost" : "Network";

        var item = new OpenPortItem
        {
            Protocol = proto,
            LocalAddress = localAddress,
            Port = port,
            ProcessId = processId,
            ProcessName = string.IsNullOrWhiteSpace(processName) ? "unknown" : processName,
            Exposure = exposure,
        };

        if (isLocal)
        {
            item.ServiceHint = KnownServiceHint(port, proto);
            item.RiskLevel = "Low";
            item.Recommendation = "Safe (Local Only)";
            item.Reason = "Bound to loopback only — not reachable from LAN or Internet.";
            return item;
        }

        // Network-exposed listener on a desktop/workstation PC
        (item.ServiceHint, item.RiskLevel, item.Recommendation, item.Reason) = port switch
        {
            23 => ("Telnet", "Critical", "Close",
                "Unencrypted remote shell. Disable Telnet immediately on any desktop PC."),
            21 => ("FTP", "Critical", "Close",
                "Cleartext file transfer protocol exposes credentials. Disable or replace with SFTP."),
            69 => ("TFTP", "Critical", "Close",
                "Unauthenticated trivial file transfer should never be open on a desktop PC."),
            135 => ("Windows RPC Endpoint Mapper", "High", "Restrict to Localhost",
                "Windows RPC exposed to network interfaces; block inbound port 135 on Public/untrusted firewalls."),
            137 or 138 or 139 => ("NetBIOS / Legacy SMB", "Critical", "Close",
                "Legacy NetBIOS name/session service. Disable NetBIOS over TCP/IP in adapter settings."),
            445 => ("SMB File Sharing", "Critical", "Close",
                "Primary ransomware & lateral-movement target. Block inbound TCP 445 on desktop firewall unless explicitly sharing files on a trusted LAN."),
            1433 or 1521 or 3306 or 5432 or 6379 or 27017 => ($"{KnownServiceHint(port, proto)} Database", "Critical", "Restrict to Localhost",
                "Database engine listening on all interfaces. Bind to 127.0.0.1 unless remote clients are explicitly required."),
            2375 => ("Unauthenticated Docker API", "Critical", "Close",
                "Unencrypted Docker daemon socket grants instant root/admin takeover. Bind to localhost or require TLS."),
            3389 => ("Remote Desktop (RDP)", "High", "Close",
                "Direct RDP exposure is heavily brute-forced. Close inbound port 3389 and use a reverse tunnel (like Peripheral Monitor) or VPN instead."),
            5900 or 5901 or 5902 => ("VNC Remote Desktop", "High", "Restrict to Localhost",
                "VNC has weak default encryption/auth. Bind to 127.0.0.1 and tunnel over SSH or Peripheral Monitor."),
            5985 or 5986 => ("WinRM / PowerShell Remoting", "High", "Close",
                "Remote management interface exposed on a desktop PC. Disable WinRM service if not centrally managed."),
            1900 => ("SSDP / UPnP Discovery", "Medium", "Close",
                "UPnP discovery increases LAN attack surface. Disable SSDP Discovery if media casting/UPnP isn't needed."),
            5355 => ("LLMNR", "High", "Close",
                "LLMNR enables credential-relay attacks on local networks. Disable via Group Policy / registry."),
            5353 => ("mDNS / Bonjour", "Low", "Keep if Needed",
                "Local network discovery for printers/AirPlay. Safe on trusted home LAN; block on public Wi-Fi."),
            22 => ("SSH", "Medium", "Keep if Needed",
                "If SSH isn't needed on this desktop, disable it; otherwise enforce key-only authentication and firewall allowlists."),
            80 or 443 or 8000 or 8080 or 8443 or 3000 or 5000 or 5001 or 5173 =>
                (KnownServiceHint(port, proto), "Medium", "Restrict to Localhost",
                "Web/dev server listening on network interfaces. Bind local dev servers to 127.0.0.1 so LAN peers cannot reach them."),
            >= 49152 => ("Dynamic / Ephemeral RPC", "Info", "Keep if Needed",
                "Windows/OS ephemeral port (normal for system services; ensure host firewall blocks unsolicited inbound traffic)."),
            _ => (KnownServiceHint(port, proto), "Medium", "Keep if Needed",
                "Custom network listener. Verify the owning process is expected and block inbound access in the host firewall if unneeded.")
        };

        return item;
    }

    public static string KnownServiceHint(int port, string proto) => port switch
    {
        21 => "FTP",
        22 => "SSH",
        23 => "Telnet",
        25 => "SMTP",
        53 => "DNS",
        67 or 68 => "DHCP",
        69 => "TFTP",
        80 => "HTTP",
        110 => "POP3",
        123 => "NTP",
        135 => "MS-RPC",
        137 or 138 or 139 => "NetBIOS",
        143 => "IMAP",
        443 => "HTTPS",
        445 => "SMB",
        1433 => "SQL Server",
        1521 => "Oracle DB",
        1900 => "SSDP / UPnP",
        2375 => "Docker (unencrypted)",
        2376 => "Docker TLS",
        3000 => "Dev Web (Node/React)",
        3306 => "MySQL / MariaDB",
        3389 => "RDP",
        5000 or 5001 => "App / Kestrel HTTP",
        5173 => "Vite Dev Server",
        5353 => "mDNS",
        5355 => "LLMNR",
        5432 => "PostgreSQL",
        5900 or 5901 => "VNC",
        5985 => "WinRM HTTP",
        5986 => "WinRM HTTPS",
        6379 => "Redis",
        7680 => "Windows Delivery Optimization",
        8000 or 8080 => "HTTP Alt / Dev Server",
        8443 => "HTTPS Alt",
        27017 => "MongoDB",
        >= 49152 => $"Ephemeral {proto}",
        _ => $"{proto}/{port}"
    };

    /// <summary>
    /// Computes an overall 0-100 Desktop PC Security Score from hardening checks,
    /// risky network-exposed ports, and outdated software count.
    /// </summary>
    public static int ComputeSecurityScore(
        IEnumerable<SecurityCheckItem> checks,
        IEnumerable<OpenPortItem> ports,
        int outdatedSoftwareCount)
    {
        var score = 100;

        foreach (var c in checks)
        {
            score -= c.Status switch
            {
                "Fail" => 15,
                "Warn" => 6,
                _ => 0
            };
        }

        // Deduplicate risky network ports by (Protocol, Port) so IPv4+IPv6 dual-stack isn't double-penalized
        var riskyNetPorts = ports
            .Where(p => p.Exposure == "Network")
            .GroupBy(p => (p.Protocol, p.Port))
            .Select(g => g.First());

        var portPenalty = 0;
        foreach (var p in riskyNetPorts)
        {
            portPenalty += p.RiskLevel switch
            {
                "Critical" => 10,
                "High" => 6,
                "Medium" => 2,
                _ => 0
            };
        }
        score -= Math.Min(portPenalty, 30);

        if (outdatedSoftwareCount > 0)
            score -= Math.Min(outdatedSoftwareCount * 2, 16);

        return Math.Clamp(score, 0, 100);
    }
}
