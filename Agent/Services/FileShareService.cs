using PeripheralMonitor.Shared.Models;

namespace PeripheralMonitor.Agent.Services;

/// <summary>
/// Manages a fixed "shared" folder used for file push/pull from the dashboard.
/// Windows: C:\Users\Public\Documents\PeripheralMonitorShared
/// Linux:   /var/lib/peripheralmonitor/shared (inside systemd StateDirectory=peripheralmonitor)
///
/// All operations validate filename safety, canonical path containment, and reject
/// symlinks / NTFS junctions / reparse points to prevent privilege escalation.
/// </summary>
public class FileShareService
{
    private readonly ILogger<FileShareService> _log;
    public string SharedFolder { get; }

    private const long MaxFileSizeBytes = 50 * 1024 * 1024; // 50 MB
    private const long MaxBase64Length  = ((MaxFileSizeBytes + 2) / 3) * 4 + 4;

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public FileShareService(ILogger<FileShareService> log) : this(log, null) { }

    public FileShareService(ILogger<FileShareService> log, string? customSharedFolder)
    {
        _log = log;
        SharedFolder = !string.IsNullOrWhiteSpace(customSharedFolder)
            ? customSharedFolder
            : OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "PeripheralMonitorShared")
                : "/var/lib/peripheralmonitor/shared";

        try
        {
            if (Directory.Exists(SharedFolder) && IsReparsePoint(SharedFolder))
            {
                _log.LogError("Refusing to use shared folder {Path} because it is a symlink/junction.", SharedFolder);
                return;
            }
            Directory.CreateDirectory(SharedFolder);
            _log.LogInformation("Shared folder ready: {Path}", SharedFolder);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to create shared folder at {Path}", SharedFolder);
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Validates a filename is strictly a single safe filename (no separators, drive qualifiers,
    /// NTFS ADS ':', reserved Windows device names, or symlinks/junctions) inside SharedFolder.
    /// </summary>
    public bool TryResolvePath(string fileName, out string fullPath, out string? error)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(fileName))
        {
            error = "File name is required";
            return false;
        }

        if (fileName is "." or ".." ||
            fileName.Length > 255 ||
            fileName.Contains('/') || fileName.Contains('\\') ||
            fileName.Contains(':') ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            fileName.Any(char.IsControl) ||
            Path.IsPathRooted(fileName) ||
            Path.GetFileName(fileName) != fileName)
        {
            error = "Invalid file name";
            return false;
        }

        var baseName = Path.GetFileNameWithoutExtension(fileName);
        if (ReservedWindowsNames.Contains(fileName) || ReservedWindowsNames.Contains(baseName))
        {
            error = "Reserved file name is not allowed";
            return false;
        }

        var rootFull = Path.GetFullPath(SharedFolder);
        if (Directory.Exists(rootFull) && IsReparsePoint(rootFull))
        {
            error = "Shared folder is a symlink or junction — access refused";
            return false;
        }

        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        var candidate = Path.GetFullPath(Path.Combine(rootFull, fileName));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(rootWithSep, cmp))
        {
            error = "Resolved path escapes shared folder";
            return false;
        }

        if ((File.Exists(candidate) || Directory.Exists(candidate)) && IsReparsePoint(candidate))
        {
            error = "Symlinks are not allowed in the shared folder";
            return false;
        }

        fullPath = candidate;
        error = null;
        return true;
    }

    public async Task<AgentCommandResult> SaveFileAsync(FilePushRequest req)
    {
        if (!TryResolvePath(req.FileName, out var path, out var err))
            return new AgentCommandResult(req.CommandId, false, err);

        if (string.IsNullOrEmpty(req.Base64Content) || req.Base64Content.Length > MaxBase64Length)
            return new AgentCommandResult(req.CommandId, false, $"File exceeds {MaxFileSizeBytes / (1024 * 1024)}MB limit");

        try
        {
            var bytes = Convert.FromBase64String(req.Base64Content);
            if (bytes.LongLength > MaxFileSizeBytes)
                return new AgentCommandResult(req.CommandId, false, $"File exceeds {MaxFileSizeBytes / (1024 * 1024)}MB limit");

            Directory.CreateDirectory(SharedFolder);
            if (IsReparsePoint(SharedFolder) || (File.Exists(path) && IsReparsePoint(path)))
                return new AgentCommandResult(req.CommandId, false, "Symlink/junction detected — write refused");

            await File.WriteAllBytesAsync(path, bytes);
            _log.LogInformation("Received file via push: {Path} ({Size} bytes)", path, bytes.LongLength);
            return new AgentCommandResult(req.CommandId, true, $"Saved {req.FileName} ({bytes.LongLength:N0} bytes)");
        }
        catch (FormatException)
        {
            return new AgentCommandResult(req.CommandId, false, "Invalid file content encoding");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to save pushed file {Name}", req.FileName);
            return new AgentCommandResult(req.CommandId, false, ex.Message);
        }
    }

    public async Task<FilePullResult> ReadFileAsync(FilePullRequest req)
    {
        if (!TryResolvePath(req.FileName, out var path, out var err))
            return new FilePullResult(req.CommandId, false, err, null, null);

        try
        {
            if (!File.Exists(path))
                return new FilePullResult(req.CommandId, false, "File not found", null, null);
            if (IsReparsePoint(path))
                return new FilePullResult(req.CommandId, false, "Symlinks are not allowed", null, null);

            var info = new FileInfo(path);
            if (info.Length > MaxFileSizeBytes)
                return new FilePullResult(req.CommandId, false, $"File exceeds {MaxFileSizeBytes / (1024 * 1024)}MB limit", null, null);

            var bytes = await File.ReadAllBytesAsync(path);
            _log.LogInformation("Sending file via pull: {Path} ({Size} bytes)", path, bytes.LongLength);
            return new FilePullResult(req.CommandId, true, null, req.FileName, Convert.ToBase64String(bytes));
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to read file {Name}", req.FileName);
            return new FilePullResult(req.CommandId, false, ex.Message, null, null);
        }
    }

    public FileDeleteResult DeleteFile(FileDeleteRequest req)
    {
        if (!TryResolvePath(req.FileName, out var path, out var err))
            return new FileDeleteResult(req.CommandId, false, err);

        try
        {
            if (!File.Exists(path))
                return new FileDeleteResult(req.CommandId, false, "File not found");
            if (IsReparsePoint(path))
                return new FileDeleteResult(req.CommandId, false, "Symlinks are not allowed");

            File.Delete(path);
            _log.LogInformation("Deleted shared file: {Path}", path);
            return new FileDeleteResult(req.CommandId, true, $"Deleted {req.FileName}");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to delete file {Name}", req.FileName);
            return new FileDeleteResult(req.CommandId, false, ex.Message);
        }
    }

    public SharedFolderListing ListFiles(string commandId)
    {
        try
        {
            if (Directory.Exists(SharedFolder) && IsReparsePoint(SharedFolder))
                return new SharedFolderListing(commandId, false, "Shared folder is a symlink/junction", SharedFolder, null);

            var files = new DirectoryInfo(SharedFolder).GetFiles()
                .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0)
                .Select(f => new SharedFileInfo(f.Name, f.Length, f.LastWriteTimeUtc))
                .OrderByDescending(f => f.ModifiedAt)
                .ToList();
            return new SharedFolderListing(commandId, true, null, SharedFolder, files);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to list shared folder");
            return new SharedFolderListing(commandId, false, ex.Message, SharedFolder, null);
        }
    }
}
