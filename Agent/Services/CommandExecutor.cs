using System.Diagnostics;
using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Agent.Services;

/// <summary>
/// Executes power commands (restart / shutdown / cancel) issued by the server.
/// Windows: shutdown.exe. Linux: sudo -n /sbin/shutdown (requires sudoers rule from install.sh).
/// </summary>
public class CommandExecutor
{
    private readonly ILogger<CommandExecutor> _log;

    public CommandExecutor(ILogger<CommandExecutor> log) => _log = log;

    public async Task<AgentCommandResult> ExecuteAsync(AgentCommandPayload cmd)
    {
        try
        {
            return cmd.Type switch
            {
                AgentCommandType.Restart        => await RunPowerCommand(cmd, restart: true),
                AgentCommandType.Shutdown       => await RunPowerCommand(cmd, restart: false),
                AgentCommandType.CancelShutdown => await CancelAsync(cmd),
                _ => new AgentCommandResult(cmd.CommandId, false, $"Unsupported command: {cmd.Type}")
            };
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Command {Id} ({Type}) failed", cmd.CommandId, cmd.Type);
            return new AgentCommandResult(cmd.CommandId, false, ex.Message);
        }
    }

    private async Task<AgentCommandResult> RunPowerCommand(AgentCommandPayload cmd, bool restart)
    {
        var delay = Math.Clamp(cmd.DelaySeconds ?? 60, 0, 86400);
        _log.LogWarning("Executing {Type} in {Delay}s (command {Id})", cmd.Type, delay, cmd.CommandId);

        string file, args, whenLabel;
        if (OperatingSystem.IsWindows())
        {
            file = "shutdown.exe";
            args = restart
                ? $"/r /t {delay} /c \"Remote restart initiated by Peripheral Monitor\""
                : $"/s /t {delay} /c \"Remote shutdown initiated by Peripheral Monitor\"";
            whenLabel = $"{delay}s";
        }
        else
        {
            file = "sudo";
            var flag = restart ? "-r" : "-h";
            if (delay == 0)
            {
                args = $"-n /sbin/shutdown {flag} now";
                whenLabel = "now";
            }
            else
            {
                var mins = Math.Max((int)Math.Ceiling(delay / 60.0), 1);
                args = $"-n /sbin/shutdown {flag} +{mins}";
                whenLabel = $"{mins}m";
            }
        }

        var (exit, stderr) = await RunProcessAsync(file, args, TimeSpan.FromSeconds(10));
        return exit == 0
            ? new AgentCommandResult(cmd.CommandId, true, $"{cmd.Type} scheduled ({whenLabel})")
            : new AgentCommandResult(cmd.CommandId, false,
                string.IsNullOrWhiteSpace(stderr) ? $"{file} exited with code {exit}" : stderr.Trim());
    }

    private async Task<AgentCommandResult> CancelAsync(AgentCommandPayload cmd)
    {
        (string file, string args) = OperatingSystem.IsWindows()
            ? ("shutdown.exe", "/a")
            : ("sudo", "-n /sbin/shutdown -c");

        var (exit, _) = await RunProcessAsync(file, args, TimeSpan.FromSeconds(10));
        // On Windows, /a returns nonzero if no shutdown was pending — treat as success either way.
        return new AgentCommandResult(cmd.CommandId, true,
            exit == 0 ? "Pending shutdown/restart cancelled" : "No pending shutdown to cancel");
    }

    private async Task<(int exitCode, string stderr)> RunProcessAsync(string file, string args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = file,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {file}");

        // Drain stdout & stderr concurrently before waiting so pipes never deadlock.
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{file} timed out after {timeout.TotalSeconds:F0}s");
        }

        _ = await stdoutTask;
        var err = await stderrTask;
        if (proc.ExitCode != 0 && !string.IsNullOrWhiteSpace(err))
            _log.LogWarning("{File} {Args} -> exit {Code}: {Err}", file, args, proc.ExitCode, err.Trim());

        return (proc.ExitCode, err);
    }
}
