using System.Globalization;
using System.Text.Json;
using WRSM.Server.Config;

namespace WRSM.Server.Backups;

public interface IManualBackupRunner
{
    Task<ManualBackupRunResult> RunAsync(ManualBackupMode mode, CancellationToken cancellationToken);
}

public sealed class ManualBackupService : IManualBackupRunner
{
    private readonly WrsmConfig _config;

    public ManualBackupService(WrsmConfig config)
    {
        _config = config;
    }

    public ManualBackupState GetState()
    {
        var directory = ResolveBackupDirectory();
        return new ManualBackupState(
            directory,
            true,
            "WRSM native backup",
            _config.Backups.TimeZoneId,
            _config.Backups.HourlyTaskName,
            _config.Backups.DailyTaskName,
            ListBackups(directory));
    }

    public async Task<ManualBackupRunResult> RunAsync(ManualBackupMode mode, CancellationToken cancellationToken)
    {
        return await RunNativeBackupAsync(mode, cancellationToken);
    }

    private string ResolveBackupDirectory()
    {
        return _config.Backups.GetEffectiveDirectory();
    }

    private Task<ManualBackupRunResult> RunNativeBackupAsync(ManualBackupMode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var gameDirectory = _config.Operations.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return Task.FromResult(new ManualBackupRunResult(false, "Windrose install folder is not configured or could not be found.", "", ""));
        }

        var modeName = mode.ToString().ToLowerInvariant();
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var modeRoot = Path.Combine(ResolveBackupDirectory(), modeName);
        var finalDirectory = UniqueDirectory(Path.Combine(modeRoot, timestamp));
        var workingDirectory = finalDirectory + ".inprogress";

        try
        {
            if (Directory.Exists(workingDirectory))
            {
                Directory.Delete(workingDirectory, recursive: true);
            }

            Directory.CreateDirectory(workingDirectory);

            var filesCopied = 0;
            var warnings = new List<string>();
            filesCopied += CopyFileIfExists(
                Path.Combine(gameDirectory, "R5", "ServerDescription.json"),
                Path.Combine(workingDirectory, "R5", "ServerDescription.json"),
                cancellationToken);
            filesCopied += CopyDirectoryIfExists(
                Path.Combine(gameDirectory, "R5", "Saved", "SaveProfiles"),
                Path.Combine(workingDirectory, "R5", "Saved", "SaveProfiles"),
                warnings,
                cancellationToken);
            filesCopied += CopyDirectoryIfExists(
                Path.Combine(gameDirectory, "R5", "Content", "Paks", "~mods"),
                Path.Combine(workingDirectory, "R5", "Content", "Paks", "~mods"),
                warnings,
                cancellationToken);
            filesCopied += CopyDirectoryIfExists(
                Path.Combine(gameDirectory, "R5", "Content", "Paks", "LogicMods"),
                Path.Combine(workingDirectory, "R5", "Content", "Paks", "LogicMods"),
                warnings,
                cancellationToken);
            filesCopied += CopyDirectoryIfExists(
                Path.Combine(gameDirectory, "WindrosePlus", "Mods"),
                Path.Combine(workingDirectory, "WindrosePlus", "Mods"),
                warnings,
                cancellationToken);
            filesCopied += CopyDirectoryIfExists(
                Path.Combine(gameDirectory, "cpp-mods"),
                Path.Combine(workingDirectory, "cpp-mods"),
                warnings,
                cancellationToken);

            if (filesCopied == 0)
            {
                Directory.Delete(workingDirectory, recursive: true);
                return Task.FromResult(new ManualBackupRunResult(false, "No Windrose config, world, or mod files were found to back up.", "", ""));
            }

            var metadata = JsonSerializer.Serialize(
                new
                {
                    CreatedAt = DateTimeOffset.UtcNow,
                    Mode = mode.ToString(),
                    SourceProfile = Path.Combine(gameDirectory, "R5", "Saved", "SaveProfiles"),
                    Note = warnings.Count == 0
                        ? $"WRSM native backup copied {filesCopied} files. The Windrose server was not stopped."
                        : $"WRSM native backup copied {filesCopied} files and skipped {warnings.Count} locked or unreadable files. The Windrose server was not stopped.",
                    GameDirectory = gameDirectory,
                    FilesCopied = filesCopied,
                    Warnings = warnings
                },
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(workingDirectory, "backup-info.json"), metadata);

            Directory.Move(workingDirectory, finalDirectory);
            var warningSummary = warnings.Count == 0 ? "" : $" Skipped {warnings.Count} locked or unreadable files.";
            return Task.FromResult(new ManualBackupRunResult(
                true,
                $"{mode} backup completed with WRSM native backup ({filesCopied} files).{warningSummary}",
                "",
                string.Join(Environment.NewLine, warnings)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            TryDeleteDirectory(workingDirectory);
            return Task.FromResult(new ManualBackupRunResult(false, $"WRSM native backup failed: {ex.Message}", "", ex.ToString()));
        }
    }

    private static string UniqueDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return path;
        }

        for (var index = 1; index < 1000; index++)
        {
            var candidate = $"{path}-{index}";
            if (!Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return $"{path}-{Guid.NewGuid():N}";
    }

    private static int CopyFileIfExists(string source, string destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(source))
        {
            return 0;
        }

        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
        File.Copy(source, destination, overwrite: true);
        return 1;
    }

    private static int CopyDirectoryIfExists(
        string source,
        string destination,
        ICollection<string> warnings,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(source))
        {
            return 0;
        }

        var filesCopied = 0;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relativePath);
            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }
            try
            {
                File.Copy(file, target, overwrite: true);
                filesCopied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Skipped {relativePath}: {ex.Message}");
            }
        }

        return filesCopied;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static IReadOnlyList<ManualBackupEntry> ListBackups(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        var entries = new List<ManualBackupEntry>();
        foreach (var mode in new[] { ManualBackupMode.Hourly, ManualBackupMode.Daily })
        {
            var modeRoot = Path.Combine(directory, mode.ToString().ToLowerInvariant());
            if (!Directory.Exists(modeRoot))
            {
                continue;
            }

            foreach (var backup in Directory.EnumerateDirectories(modeRoot))
            {
                var info = new DirectoryInfo(backup);
                if (info.Name.EndsWith(".inprogress", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                entries.Add(ReadEntry(info, mode));
            }
        }

        return entries
            .OrderByDescending(entry => entry.CreatedAt ?? DateTimeOffset.MinValue)
            .ToArray();
    }

    private static ManualBackupEntry ReadEntry(DirectoryInfo directory, ManualBackupMode fallbackMode)
    {
        var metadataPath = Path.Combine(directory.FullName, "backup-info.json");
        if (!File.Exists(metadataPath))
        {
            return new ManualBackupEntry(directory.Name, directory.FullName, fallbackMode.ToString(), directory.LastWriteTimeUtc, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(metadataPath));
            var root = document.RootElement;
            var createdAt = root.TryGetProperty("CreatedAt", out var createdAtElement) &&
                DateTimeOffset.TryParse(createdAtElement.GetString(), out var parsedCreatedAt)
                ? parsedCreatedAt
                : (DateTimeOffset?)directory.LastWriteTimeUtc;
            var mode = root.TryGetProperty("Mode", out var modeElement)
                ? modeElement.GetString() ?? fallbackMode.ToString()
                : fallbackMode.ToString();
            var note = root.TryGetProperty("Note", out var noteElement)
                ? noteElement.GetString()
                : null;
            var source = root.TryGetProperty("SourceProfile", out var sourceElement)
                ? sourceElement.GetString()
                : null;

            return new ManualBackupEntry(directory.Name, directory.FullName, mode, createdAt, note, source);
        }
        catch (JsonException)
        {
            return new ManualBackupEntry(directory.Name, directory.FullName, fallbackMode.ToString(), directory.LastWriteTimeUtc, "Metadata could not be read.", null);
        }
    }
}

public enum ManualBackupMode
{
    Hourly,
    Daily
}

public sealed record ManualBackupState(
    string Directory,
    bool RunnerAvailable,
    string Runner,
    string TimeZoneId,
    string HourlyTaskName,
    string DailyTaskName,
    IReadOnlyList<ManualBackupEntry> Backups);

public sealed record ManualBackupEntry(
    string Name,
    string FullPath,
    string Mode,
    DateTimeOffset? CreatedAt,
    string? Note,
    string? SourceProfile);

public sealed record ManualBackupRunResult(
    bool Success,
    string Message,
    string StandardOutput,
    string StandardError);
