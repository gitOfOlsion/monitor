using System.Diagnostics;
using System.Runtime.Versioning;
using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Agent.Services;

/// <summary>
/// Enforces Application Control policy on Windows (WMI Win32_ProcessStartTrace)
/// and Linux (/proc polling). Only targets interactive user sessions (never Session 0
/// on Windows, never our own process, and never protected OS processes).
/// </summary>
public sealed class AppControlEnforcer : IDisposable
{
    private readonly Microsoft.Extensions.Logging.ILogger _log;
    private readonly object _sync = new();
    private AppControlPolicy? _policy;
    private ManagementEventWatcherWrapper? _winWatcher;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    // Processes we must never kill regardless of policy (safety guard).
    private static readonly HashSet<string> _protectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows core & agent
        "PeripheralMonitor.Agent", "explorer", "winlogon", "csrss", "services",
        "lsass", "smss", "wininit", "svchost", "dwm", "system", "msiexec",
        "RuntimeBroker", "fontdrvhost", "sihost", "taskhostw", "ctfmon",
        "WmiPrvSE", "MsMpEng", "TrustedInstaller", "TiWorker", "conhost", "dllhost",
        // Linux core daemons & shells
        "systemd", "init", "sshd", "x11vnc", "sudo", "dbus-daemon", "systemd-journald",
        "systemd-udevd", "systemd-logind", "bash", "sh", "dash", "Xorg", "Xwayland"
    };

    public AppControlEnforcer(Microsoft.Extensions.Logging.ILogger log) => _log = log;

    /// <summary>Apply a new policy. Enabled=false (or null) tears enforcement down.</summary>
    public void Apply(AppControlPolicy? policy)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _policy = policy;
            if (policy is { Enabled: true })
            {
                var exts = policy.BlockedExtensions ?? [];
                var pats = policy.BlockedNamePatterns ?? [];
                _log.LogInformation("AppControl: enabling enforcement. Blocked ext=[{Ext}] patterns=[{Pat}]",
                    string.Join(",", exts), string.Join(",", pats));
                StartLocked();
            }
            else
            {
                _log.LogInformation("AppControl: disabling enforcement");
                StopLocked();
            }
        }
    }

    private void StartLocked()
    {
        StopLocked();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                _winWatcher = new ManagementEventWatcherWrapper(OnWindowsProcessStarted, _log);
                _winWatcher.Start();
            }
            catch (Exception ex) { _log.LogWarning(ex, "AppControl: failed to start Windows watcher"); }
        }
        else
        {
            _ = Task.Run(() => LinuxPollLoop(ct), ct);
        }
    }

    private void StopLocked()
    {
        try { _cts?.Cancel(); } catch { }
        if (OperatingSystem.IsWindows())
            try { _winWatcher?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _winWatcher = null;
        _cts = null;
    }

    /// <summary>Decide whether an image path is blocked under the current policy.</summary>
    public bool IsBlocked(string imagePath)
    {
        var policy = _policy;
        if (policy is not { Enabled: true } || string.IsNullOrEmpty(imagePath)) return false;

        var fileName  = Path.GetFileName(imagePath);
        var nameNoExt = Path.GetFileNameWithoutExtension(imagePath);
        var ext       = Path.GetExtension(imagePath);

        if (_protectedNames.Contains(nameNoExt) || _protectedNames.Contains(fileName))
            return false;

        foreach (var allow in policy.AllowedNamePatterns ?? [])
            if (!string.IsNullOrWhiteSpace(allow) &&
                fileName.Contains(allow, StringComparison.OrdinalIgnoreCase))
                return false;

        foreach (var be in policy.BlockedExtensions ?? [])
            if (!string.IsNullOrWhiteSpace(be) &&
                ext.Equals(be.StartsWith('.') ? be : "." + be, StringComparison.OrdinalIgnoreCase))
                return true;

        foreach (var bp in policy.BlockedNamePatterns ?? [])
            if (!string.IsNullOrWhiteSpace(bp) &&
                fileName.Contains(bp, StringComparison.OrdinalIgnoreCase))
                return true;

        if (policy.BlockInstallers)
        {
            var n = nameNoExt.ToLowerInvariant();
            if (n.Contains("setup") || n.Contains("install") || n.EndsWith("_inst"))
                return true;
        }

        return false;
    }

    private void OnWindowsProcessStarted(int pid, string imagePath)
    {
        try
        {
            if (pid <= 4 || pid == Environment.ProcessId) return;
            if (!IsBlocked(imagePath)) return;

            using var p = Process.GetProcessById(pid);
            // CRITICAL: Only kill processes running in an interactive user session (> 0), never Session 0 services.
            if (p.SessionId == 0) return;

            p.Kill(entireProcessTree: true);
            _log.LogWarning("AppControl: BLOCKED and terminated {Path} (pid {Pid}, session {Session})",
                imagePath, pid, p.SessionId);
        }
        catch (ArgumentException) { /* process already exited */ }
        catch (Exception ex) { _log.LogWarning(ex, "AppControl: failed to terminate pid {Pid}", pid); }
    }

    private async Task LinuxPollLoop(CancellationToken ct)
    {
        var seen = new HashSet<int>();
        var selfPid = Environment.ProcessId;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                foreach (var dir in Directory.GetDirectories("/proc"))
                {
                    var name = Path.GetFileName(dir);
                    if (!int.TryParse(name, out var pid) || pid <= 1 || pid == selfPid || !seen.Add(pid))
                        continue;

                    var exeLink = $"/proc/{pid}/exe";
                    string? target = null;
                    try { target = File.ResolveLinkTarget(exeLink, true)?.FullName; } catch { }
                    if (target != null && IsBlocked(target))
                    {
                        try
                        {
                            using var proc = Process.GetProcessById(pid);
                            proc.Kill(entireProcessTree: true);
                            _log.LogWarning("AppControl(Linux): blocked {P} (pid {Pid})", target, pid);
                        }
                        catch { }
                    }
                }
                if (seen.Count > 5000) seen.Clear();
            }
            catch { }

            try { await Task.Delay(1000, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
        }
    }
}

/// <summary>
/// Thin wrapper around WMI Win32_ProcessStartTrace so the rest of the agent has
/// no hard compile dependency on System.Management symbols in its signature.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ManagementEventWatcherWrapper : IDisposable
{
    private readonly Action<int, string> _onStart;
    private readonly Microsoft.Extensions.Logging.ILogger _log;
    private System.Management.ManagementEventWatcher? _watcher;

    public ManagementEventWatcherWrapper(Action<int, string> onStart, Microsoft.Extensions.Logging.ILogger log)
    { _onStart = onStart; _log = log; }

    public void Start()
    {
        var query = new System.Management.WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace");
        _watcher = new System.Management.ManagementEventWatcher(query);
        _watcher.EventArrived += (_, e) =>
        {
            try
            {
                var props = e.NewEvent.Properties;
                var pidObj = props["ProcessID"]?.Value;
                var nameObj = props["ProcessName"]?.Value;
                int pid = pidObj != null ? Convert.ToInt32(pidObj) : 0;
                var procName = nameObj?.ToString() ?? "";
                if (pid <= 0) return;

                string imagePath = procName;
                try
                {
                    using var p = Process.GetProcessById(pid);
                    imagePath = p.MainModule?.FileName ?? procName;
                }
                catch { /* fall back to bare name from the trace */ }

                _onStart(pid, imagePath);
            }
            catch (Exception ex) { _log.LogDebug(ex, "AppControl: event handling error"); }
        };
        _watcher.Start();
    }

    public void Dispose()
    {
        try { _watcher?.Stop(); } catch { }
        try { _watcher?.Dispose(); } catch { }
        _watcher = null;
    }
}
