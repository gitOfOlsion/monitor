using System.Text;
using System.Text.Json;
using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Agent.Services;

/// <summary>
/// Durable, restart-safe event storage backed by append-only JSONL files in a
/// location that survives agent reinstall (%ProgramData% on Windows,
/// /var/lib/peripheralmonitor on Linux).
/// </summary>
public sealed class EventStore
{
    private const long MaxHistoryBytes = 50L * 1024 * 1024; // rotate history at 50 MB

    private readonly string _dir;
    private readonly string _outboxPath;
    private readonly string _historyPath;
    private readonly object _lock = new();
    private readonly Microsoft.Extensions.Logging.ILogger _log;

    public EventStore(Microsoft.Extensions.Logging.ILogger log) : this(log, null) { }

    public EventStore(Microsoft.Extensions.Logging.ILogger log, string? customDataDir)
    {
        _log = log;
        var preferred = !string.IsNullOrWhiteSpace(customDataDir) ? customDataDir : ResolveDataDir();
        _dir = EnsureWritableDir(preferred);
        _outboxPath  = Path.Combine(_dir, "outbox.jsonl");
        _historyPath = Path.Combine(_dir, "history.jsonl");
        _log.LogInformation("EventStore data dir: {Dir}", _dir);
    }

    private string EnsureWritableDir(string preferred)
    {
        try
        {
            Directory.CreateDirectory(preferred);
            return preferred;
        }
        catch (Exception ex)
        {
            var fallback = Path.Combine(AppContext.BaseDirectory, "data");
            _log.LogWarning(ex, "Could not create EventStore dir {Dir}; falling back to {Fallback}", preferred, fallback);
            try { Directory.CreateDirectory(fallback); } catch { }
            return fallback;
        }
    }

    private static string ResolveDataDir()
    {
        if (OperatingSystem.IsWindows())
        {
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(programData, "PeripheralMonitor");
        }
        return "/var/lib/peripheralmonitor";
    }

    public DeviceChangedPayload Record(DeviceChangedPayload payload)
    {
        if (payload.EventId == Guid.Empty)
            payload = payload with { EventId = Guid.NewGuid() };

        var line = JsonSerializer.Serialize(payload);
        lock (_lock)
        {
            try
            {
                RotateHistoryIfNeeded();
                File.AppendAllText(_historyPath, line + "\n");
            }
            catch (Exception ex) { _log.LogWarning(ex, "Failed to append to history"); }

            try { File.AppendAllText(_outboxPath, line + "\n"); }
            catch (Exception ex) { _log.LogWarning(ex, "Failed to append to outbox"); }
        }
        return payload;
    }

    private void RotateHistoryIfNeeded()
    {
        if (!File.Exists(_historyPath)) return;
        var len = new FileInfo(_historyPath).Length;
        if (len < MaxHistoryBytes) return;
        var prev = _historyPath + ".prev";
        File.Move(_historyPath, prev, overwrite: true);
    }

    public List<DeviceChangedPayload> GetPending()
    {
        lock (_lock)
        {
            var list = new List<DeviceChangedPayload>();
            if (!File.Exists(_outboxPath)) return list;
            try
            {
                foreach (var line in File.ReadAllLines(_outboxPath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var p = JsonSerializer.Deserialize<DeviceChangedPayload>(line);
                        if (p != null) list.Add(p);
                    }
                    catch { /* skip malformed line */ }
                }
            }
            catch (Exception ex) { _log.LogWarning(ex, "Failed to read outbox"); }
            return list;
        }
    }

    public void MarkDelivered(IEnumerable<Guid> deliveredIds)
    {
        var delivered = new HashSet<Guid>(deliveredIds);
        if (delivered.Count == 0) return;

        lock (_lock)
        {
            if (!File.Exists(_outboxPath)) return;
            try
            {
                var keep = new List<string>();
                foreach (var line in File.ReadAllLines(_outboxPath))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var p = JsonSerializer.Deserialize<DeviceChangedPayload>(line);
                        if (p != null && !delivered.Contains(p.EventId))
                            keep.Add(line);
                    }
                    catch { /* drop malformed */ }
                }

                var tmp = _outboxPath + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                {
                    foreach (var l in keep) sw.WriteLine(l);
                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, _outboxPath, overwrite: true);
            }
            catch (Exception ex) { _log.LogWarning(ex, "Failed to trim outbox"); }
        }
    }

    public int PendingCount()
    {
        lock (_lock)
        {
            if (!File.Exists(_outboxPath)) return 0;
            try { return File.ReadAllLines(_outboxPath).Count(l => !string.IsNullOrWhiteSpace(l)); }
            catch { return 0; }
        }
    }
}
