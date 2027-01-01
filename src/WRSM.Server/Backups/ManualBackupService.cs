using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WRSM.Server.Config;
using WRSM.Server.Operations;

namespace WRSM.Server.Backups;

public interface IManualBackupRunner
{
    Task<ManualBackupRunResult> RunAsync(ManualBackupMode mode, CancellationToken cancellationToken);

    // Like RunAsync, but a backup lock that stays taken for longer than lockTimeout (another backup, a restore or a
    // download is running) ends in a Conflict result instead of waiting on. For callers that hold the server
    // operation slot and must not wait without bound. A runner without a lock has nothing to wait for.
    Task<ManualBackupRunResult> RunAsync(ManualBackupMode mode, TimeSpan lockTimeout, CancellationToken cancellationToken)
    {
        return RunAsync(mode, cancellationToken);
    }

    // Whether the active server has a restorable backup of the mode (complete and holding a world) taken at or after
    // since. Null when the runner cannot tell.
    bool? HasRestorableBackupSince(ManualBackupMode mode, DateTimeOffset since)
    {
        return null;
    }
}

public sealed class ManualBackupService : IManualBackupRunner
{
    // The message recorded when a RocksDB folder kept changing while it was copied. Public so callers and tests can match it.
    public const string UnstableDatabaseMessage = "World database changed during the copy; the server was saving.";

    public const string NoWorldMessage = "Backup has no world save data.";

    // The result of a bounded run that could not get the backup lock in time.
    public const string BackupBusyMessage = "Another backup, restore or download is in progress.";

    public const string DiskFullMessage = "The backup disk is full.";

    private const int MaxRecordedSkippedFiles = 50;
    private const int MaxStableCopyAttempts = 3;

    // Backups of a mode that cannot be restored (incomplete, or without a world) are kept apart from the restorable ones:
    // the newest few stay for inspection and never count towards the mode's keep.
    private const int UnrestorableKeep = 2;

    // The free space a backup needs beyond the size of what it copies: the metadata, and a world that grows while it is
    // being copied.
    private const long MinFreeSpaceMarginBytes = 32L * 1024 * 1024;

    // Win32 ERROR_HANDLE_DISK_FULL and ERROR_DISK_FULL as IOException HResults.
    private const int HandleDiskFullHResult = unchecked((int)0x80070027);
    private const int DiskFullHResult = unchecked((int)0x80070070);

    private readonly WrsmConfig _config;
    private readonly IServerProcessManager? _processes;
    private readonly ILogger<ManualBackupService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, long SizeBytes)> _sizeCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, bool HasWorld)> _worldCache =
        new(StringComparer.OrdinalIgnoreCase);

    // How long a delete waits for a running backup, restore or download before reporting a conflict.
    internal TimeSpan DeleteLockTimeout { get; set; } = TimeSpan.FromSeconds(10);

    // How long a download waits for a running backup or restore before reporting a conflict.
    internal TimeSpan DownloadLockTimeout { get; set; } = TimeSpan.FromSeconds(10);

    // A download holds the backup lock while it streams, so its length is capped: a stalled client can never keep
    // scheduled backups, deletes and restores waiting indefinitely. Downloads go to localhost, so this is generous.
    internal TimeSpan DownloadMaxDuration { get; set; } = TimeSpan.FromMinutes(30);

    // How long a restore waits for a running backup or download before reporting a conflict. A restore holds the
    // server operation slot while it waits, so it must not wait without bound.
    internal TimeSpan RestoreLockTimeout { get; set; } = TimeSpan.FromMinutes(5);

    // Test seam: called after each file of a RocksDB folder is copied, with the folder path and the attempt number, so a
    // test can change the folder while it is being copied the way a running server does.
    internal Action<string, int>? AfterRocksDbFileCopied { get; set; }

    // Test seam: called with the relative path of each file just before it is copied, inside the copy's error handling,
    // so a test can make one copy fail the way the disk would.
    internal Action<string>? BeforeFileCopied { get; set; }

    // Test seam: the bytes free for this account on the volume holding a path, or null when that cannot be told.
    internal Func<string, long?> FreeSpaceProbe { get; set; } = ProbeFreeSpace;

    // The process manager only tells a backup whether the game was running when it was taken; without one that is recorded as unknown.
    public ManualBackupService(
        WrsmConfig config,
        ILogger<ManualBackupService>? logger = null,
        RestoreRecoveryService? recovery = null,
        IServerProcessManager? processes = null)
    {
        _config = config;
        _processes = processes;
        _logger = logger ?? NullLogger<ManualBackupService>.Instance;
        // Without a process manager the default instance can inspect and journal but never repairs.
        Recovery = recovery ?? new RestoreRecoveryService(config);
    }

    internal RestoreRecoveryService Recovery { get; }

    public ManualBackupState GetState()
    {
        var directory = ResolveBackupDirectory();
        // The notice is for the admin; it stays quiet while this process is itself swapping a restore into place.
        var recovery = Recovery.InspectForDisplay();
        return new ManualBackupState(
            directory,
            true,
            "WRSM native backup",
            TimeZoneResolver.DisplayId(_config.Backups.TimeZoneId),
            _config.Backups.HourlyTaskName,
            _config.Backups.DailyTaskName,
            ListBackups(directory, GetActiveServer().ServerId),
            recovery.Notice,
            recovery.Blocked);
    }

    public async Task<ManualBackupRunResult> RunAsync(ManualBackupMode mode, CancellationToken cancellationToken)
    {
        using var exclusive = await AcquireExclusiveAsync(null, cancellationToken);
        return await RunExclusiveAsync(mode, cancellationToken);
    }

    // The scheduled runs above wait for the lock as long as it takes. A run that holds the server operation slot while
    // it waits (the backup before an update) uses this one: a backup download can hold the lock for half an hour.
    public async Task<ManualBackupRunResult> RunAsync(
        ManualBackupMode mode,
        TimeSpan lockTimeout,
        CancellationToken cancellationToken)
    {
        using var exclusive = await AcquireExclusiveAsync(lockTimeout, cancellationToken);
        if (exclusive is null)
        {
            return new ManualBackupRunResult(false, BackupBusyMessage, "", "", Complete: false, Conflict: true);
        }

        return await RunExclusiveAsync(mode, cancellationToken);
    }

    public bool? HasRestorableBackupSince(ManualBackupMode mode, DateTimeOffset since)
    {
        try
        {
            var modeName = mode.ToString();
            return ListBackups(ResolveBackupDirectory(), GetActiveServer().ServerId).Any(entry =>
                !entry.Legacy &&
                string.Equals(entry.Mode, modeName, StringComparison.Ordinal) &&
                entry.Complete &&
                entry.HasWorld &&
                entry.CreatedAt >= since);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not check for existing {Mode} backups.", mode);
            return null;
        }
    }

    public string GetActiveServerId()
    {
        return GetActiveServer().ServerId;
    }

    public BackupLookup FindBackup(string? id)
    {
        if (!BackupLayout.TryParseId(id, out var location, out var error))
        {
            return new BackupLookup(BackupLookupStatus.Invalid, error, "", null);
        }

        if (!BackupLayout.TryResolvePath(ResolveBackupDirectory(), location, out var fullPath))
        {
            return new BackupLookup(BackupLookupStatus.Invalid, "Backup id is invalid.", "", null);
        }

        if (!Directory.Exists(fullPath))
        {
            return new BackupLookup(BackupLookupStatus.NotFound, "Backup was not found.", "", null);
        }

        if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
        {
            return new BackupLookup(BackupLookupStatus.Invalid, "Backup id is invalid.", "", null);
        }

        return new BackupLookup(BackupLookupStatus.Found, "", fullPath, ReadEntry(new DirectoryInfo(fullPath), location));
    }

    public async Task<BackupDeleteResult> DeleteBackupAsync(string? id, CancellationToken cancellationToken)
    {
        var lookup = FindBackup(id);
        if (lookup.Status != BackupLookupStatus.Found)
        {
            return new BackupDeleteResult(
                lookup.Status == BackupLookupStatus.NotFound ? BackupOperationOutcome.NotFound : BackupOperationOutcome.Invalid,
                lookup.Message);
        }

        using var exclusive = await AcquireExclusiveAsync(DeleteLockTimeout, cancellationToken);
        if (exclusive is null)
        {
            return new BackupDeleteResult(
                BackupOperationOutcome.Conflict,
                "A backup or restore is in progress. Try again when it finishes.");
        }

        if (!Directory.Exists(lookup.FullPath))
        {
            return new BackupDeleteResult(BackupOperationOutcome.NotFound, "Backup was not found.");
        }

        try
        {
            await Task.Run(() => DeleteDirectoryTree(lookup.FullPath), CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Backup {BackupId} could not be deleted.", lookup.Entry!.Id);
            return new BackupDeleteResult(BackupOperationOutcome.Failed, $"Backup could not be deleted: {ex.Message}");
        }

        return new BackupDeleteResult(BackupOperationOutcome.Ok, $"Deleted backup {lookup.Entry!.Id}.");
    }

    // Streams the backup as a zip into the stream returned by openDestination. The backup lock is held until the
    // stream has been written, so retention, deletes and restores cannot change the folder underneath the zip.
    // openDestination runs only after the backup was found and the lock acquired; any other outcome means nothing
    // was written and the caller can still send an ordinary error response.
    public async Task<BackupDownloadResult> DownloadAsync(
        string? id,
        Func<ManualBackupEntry, Stream> openDestination,
        CancellationToken cancellationToken)
    {
        var lookup = FindBackup(id);
        if (lookup.Status != BackupLookupStatus.Found)
        {
            return new BackupDownloadResult(
                lookup.Status == BackupLookupStatus.NotFound ? BackupOperationOutcome.NotFound : BackupOperationOutcome.Invalid,
                lookup.Message);
        }

        using var exclusive = await AcquireExclusiveAsync(DownloadLockTimeout, cancellationToken);
        if (exclusive is null)
        {
            return new BackupDownloadResult(
                BackupOperationOutcome.Conflict,
                "A backup, restore or another download is in progress. Try again when it finishes.");
        }

        if (!Directory.Exists(lookup.FullPath))
        {
            return new BackupDownloadResult(BackupOperationOutcome.NotFound, "Backup was not found.");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(DownloadMaxDuration);
        var destination = openDestination(lookup.Entry!);
        try
        {
            await Task.Run(() => BackupArchive.WriteZip(destination, lookup.FullPath, limit.Token), limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Download of backup {BackupId} was stopped after {Limit} so it cannot hold the backup lock any longer.",
                lookup.Entry!.Id,
                DownloadMaxDuration);
            throw;
        }

        return new BackupDownloadResult(BackupOperationOutcome.Ok, "");
    }

    // Runs once at startup, before anything can start the game, under the backup lock so it cannot race a run.
    internal async Task<RestoreRecoveryStatus> RecoverInterruptedRestoreAsync(CancellationToken cancellationToken)
    {
        using var exclusive = await AcquireExclusiveAsync(null, cancellationToken);
        return await Recovery.RecoverAsync(cancellationToken);
    }

    // Backup runs, deletes and restores are serialized so retention, listing and the restore swap never see a
    // half-written or half-removed backup. A null timeout waits indefinitely; a null result means the wait timed out.
    internal async Task<IDisposable?> AcquireExclusiveAsync(TimeSpan? timeout, CancellationToken cancellationToken)
    {
        var acquired = await _gate.WaitAsync(timeout ?? Timeout.InfiniteTimeSpan, cancellationToken);
        return acquired ? new GateReleaser(_gate) : null;
    }

    // The caller must hold the exclusive gate.
    internal Task<ManualBackupRunResult> RunExclusiveAsync(ManualBackupMode mode, CancellationToken cancellationToken)
    {
        return RunExclusiveAsync(mode, GetActiveServer(), protectedBackupIds: null, cancellationToken);
    }

    // Backs up the given server and install, not whatever the configuration points at by the time the copy starts, so a
    // caller that fixed its target earlier (a restore) is never moved to another install by a server switch.
    // Backups named in protectedBackupIds are never pruned by this run, whatever their age.
    // The caller must hold the exclusive gate.
    internal async Task<ManualBackupRunResult> RunExclusiveAsync(
        ManualBackupMode mode,
        BackupServerIdentity server,
        IReadOnlyCollection<string>? protectedBackupIds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var gameDirectory = server.InstallDir;
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return new ManualBackupRunResult(
                false,
                "Windrose install folder is not configured or could not be found.",
                "",
                "",
                Complete: false);
        }

        // Heal an interrupted restore first, and refuse to back up an install whose world is missing: the result
        // would look like a good backup and retention would eventually prune the real ones. A journal that only waits
        // for the server to stop does not stop a backup, because the live data is intact.
        var recovery = await Recovery.RecoverAsync(gameDirectory, cancellationToken);
        if (recovery.BlocksBackups)
        {
            return new ManualBackupRunResult(false, recovery.Notice!, "", "", Complete: false, Conflict: true);
        }

        var takenWhileRunning = await WasGameRunningAsync(cancellationToken);
        var backupRoot = ResolveBackupDirectory();
        var protectedIds = new HashSet<string>(protectedBackupIds ?? [], StringComparer.OrdinalIgnoreCase);
        return await Task.Run(
            () => RunNativeBackup(mode, server, gameDirectory, backupRoot, takenWhileRunning, protectedIds, cancellationToken),
            cancellationToken);
    }

    // True or false when the game process state is known, null when it could not be determined.
    private async Task<bool?> WasGameRunningAsync(CancellationToken cancellationToken)
    {
        if (_processes is null)
        {
            return null;
        }

        try
        {
            var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
            return game.State switch
            {
                ManagedProcessState.Running or ManagedProcessState.Starting or ManagedProcessState.Stopping => true,
                ManagedProcessState.Stopped or ManagedProcessState.Failed => false,
                _ => null
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not tell whether the server was running when the backup started.");
            return null;
        }
    }

    internal BackupServerIdentity GetActiveServer()
    {
        var gameDirectory = _config.Operations.GameDirectory;
        var server = _config.Servers.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, _config.ActiveServerId, StringComparison.Ordinal));
        var name = !string.IsNullOrWhiteSpace(server?.Name)
            ? server.Name
            : WrsmConfigStore.DefaultServerName(gameDirectory);
        return new BackupServerIdentity(BackupLayout.SanitizeServerId(_config.ActiveServerId), name, gameDirectory);
    }

    private string ResolveBackupDirectory()
    {
        return _config.Backups.GetEffectiveDirectory();
    }

    private ManualBackupRunResult RunNativeBackup(
        ManualBackupMode mode,
        BackupServerIdentity server,
        string gameDirectory,
        string backupRoot,
        bool? takenWhileRunning,
        IReadOnlySet<string> protectedBackupIds,
        CancellationToken cancellationToken)
    {
        var modeFolder = BackupLayout.ModeFolder(mode);
        var modeRoot = Path.Combine(backupRoot, server.ServerId, modeFolder);

        // The caller holds the backup lock, so no other run is writing: an in-progress folder left now is the remains of a
        // run that a crash or power loss interrupted.
        RemoveStaleInProgressFolders(backupRoot, server.ServerId);

        if (CheckFreeSpace(gameDirectory, backupRoot) is { } diskFull)
        {
            _logger.LogWarning("{Mode} backup not started: {Message}", mode, diskFull.Message);
            return diskFull;
        }

        var stamp = ReserveStamp(modeRoot);
        var finalDirectory = Path.Combine(modeRoot, BackupLayout.FolderName(stamp));
        var workingDirectory = finalDirectory + BackupLayout.InProgressSuffix;

        try
        {
            Directory.CreateDirectory(workingDirectory);

            var stats = new CopyStats();
            CopyTrackedFile(
                Path.Combine(gameDirectory, Path.Combine(BackupLayout.ServerDescriptionPath)),
                Path.Combine(workingDirectory, Path.Combine(BackupLayout.ServerDescriptionPath)),
                string.Join('/', BackupLayout.ServerDescriptionPath),
                stats,
                cancellationToken);
            CopyTrackedTree(gameDirectory, workingDirectory, BackupLayout.SaveProfilesPath, stats, cancellationToken);
            foreach (var modFolder in BackupLayout.ModFolderPaths)
            {
                CopyTrackedTree(gameDirectory, workingDirectory, modFolder, stats, cancellationToken);
            }

            if (stats.FilesCopied == 0)
            {
                Directory.Delete(workingDirectory, recursive: true);
                return stats.SkippedCount > 0
                    ? IncompleteResult(stats, backupId: null, hasWorld: false, takenWhileRunning)
                    : new ManualBackupRunResult(
                        false,
                        "No Windrose config, world, or mod files were found to back up.",
                        "",
                        "",
                        Complete: false,
                        NothingToBackUp: true);
            }

            var complete = stats.SkippedCount == 0;
            var worldIslandId = BackupWorldInspector.ReadWorldIslandId(
                Path.Combine(workingDirectory, "R5", "ServerDescription.json"));
            var hasWorld = DetectHasWorld(
                workingDirectory,
                Path.Combine(workingDirectory, Path.Combine(BackupLayout.SaveProfilesPath)),
                worldIslandId);
            var runningText = takenWhileRunning == true ? " while the server was running" : "";
            var metadata = JsonSerializer.Serialize(
                new
                {
                    CreatedAt = stamp,
                    Mode = mode.ToString(),
                    ServerId = server.ServerId,
                    ServerName = server.ServerName,
                    InstallDir = gameDirectory,
                    WorldIslandId = worldIslandId,
                    SourceProfile = Path.Combine(gameDirectory, "R5", "Saved", "SaveProfiles"),
                    Note = complete
                        ? $"WRSM native backup copied {stats.FilesCopied} files{runningText}."
                        : $"WRSM native backup copied {stats.FilesCopied} files{runningText} but {stats.SkippedCount} could not be copied. This backup is incomplete.",
                    GameDirectory = gameDirectory,
                    Complete = complete,
                    HasWorld = hasWorld,
                    TakenWhileRunning = takenWhileRunning,
                    FilesCopied = stats.FilesCopied,
                    SizeBytes = stats.BytesCopied,
                    SkippedFileCount = stats.SkippedCount,
                    SkippedFiles = stats.Skipped
                },
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(workingDirectory, BackupLayout.MetadataFileName), metadata);

            Directory.Move(workingDirectory, finalDirectory);
            var backupId = BackupLayout.BuildId(server.ServerId, modeFolder, Path.GetFileName(finalDirectory));
            // The backup just written is never a retention candidate for this run, however the names or clocks order.
            // Retention runs after every written backup: only restorable backups count towards keep, so one that cannot
            // be restored never pushes a restorable one out.
            var protectedIds = new HashSet<string>(protectedBackupIds, StringComparer.OrdinalIgnoreCase) { backupId };
            PruneRetention(backupRoot, server.ServerId, mode, protectedIds);

            if (!complete)
            {
                _logger.LogWarning(
                    "{Mode} backup {BackupId} is incomplete: {SkippedCount} file(s) could not be copied.",
                    mode,
                    backupId,
                    stats.SkippedCount);
                return IncompleteResult(stats, backupId, hasWorld, takenWhileRunning);
            }

            if (!hasWorld)
            {
                _logger.LogWarning("{Mode} backup {BackupId} holds no world save data and cannot be restored.", mode, backupId);
                return new ManualBackupRunResult(
                    false,
                    NoWorldMessage,
                    "",
                    "",
                    backupId,
                    Complete: true,
                    HasWorld: false,
                    TakenWhileRunning: takenWhileRunning);
            }

            return new ManualBackupRunResult(
                true,
                $"{mode} backup completed with WRSM native backup ({stats.FilesCopied} files).",
                "",
                "",
                backupId,
                TakenWhileRunning: takenWhileRunning);
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(workingDirectory);
            throw;
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            // A part-written backup on a full disk is worth nothing and holds the space a retry needs.
            TryDeleteDirectory(workingDirectory);
            _logger.LogWarning(ex, "{Mode} backup stopped: the backup disk is full.", mode);
            return DiskFullResult($"{DiskFullMessage} The backup was stopped and its partial copy removed. " +
                "Free up space on the backup drive or choose another backup folder.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            TryDeleteDirectory(workingDirectory);
            return new ManualBackupRunResult(
                false,
                $"WRSM native backup failed: {ex.Message}",
                "",
                ex.ToString(),
                Complete: false);
        }
    }

    private static ManualBackupRunResult DiskFullResult(string message)
    {
        return new ManualBackupRunResult(false, message, "", "", Complete: false);
    }

    internal static bool IsDiskFull(Exception exception)
    {
        return exception is IOException { HResult: DiskFullHResult or HandleDiskFullHResult };
    }

    // Refuses a backup up front when the backup volume cannot hold a copy of what it would copy. When either size cannot
    // be determined the check is skipped and the copy itself reports a full disk.
    private ManualBackupRunResult? CheckFreeSpace(string gameDirectory, string backupRoot)
    {
        var required = EstimateBackupSize(gameDirectory);
        if (required is not { } size)
        {
            return null;
        }

        long? available;
        try
        {
            available = FreeSpaceProbe(backupRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        var needed = size + Math.Max(MinFreeSpaceMarginBytes, size / 20);
        if (available is not { } free || free >= needed)
        {
            return null;
        }

        return DiskFullResult(
            $"{DiskFullMessage} The backup needs about {FormatMegabytes(needed)} and {FormatMegabytes(free)} is free on the " +
            "backup drive. Free up space on it or choose another backup folder.");
    }

    // The size of everything a backup copies, or null when it cannot be read.
    private static long? EstimateBackupSize(string gameDirectory)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        try
        {
            long total = 0;
            var description = new FileInfo(Path.Combine(gameDirectory, Path.Combine(BackupLayout.ServerDescriptionPath)));
            if (description.Exists)
            {
                total += description.Length;
            }

            foreach (var segments in BackupLayout.ModFolderPaths.Prepend(BackupLayout.SaveProfilesPath))
            {
                var directory = new DirectoryInfo(Path.Combine(gameDirectory, Path.Combine(segments)));
                if (!directory.Exists)
                {
                    continue;
                }

                foreach (var file in directory.EnumerateFiles("*", options))
                {
                    total += file.Length;
                }
            }

            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string FormatMegabytes(long bytes)
    {
        return $"{Math.Ceiling(bytes / (1024d * 1024d)).ToString("0", CultureInfo.InvariantCulture)} MB";
    }

    // GetDiskFreeSpaceEx answers for the volume a folder is on, including a mounted folder or a network share, and
    // honors disk quotas. The backup root may not exist yet, so the nearest folder that does is asked.
    private static long? ProbeFreeSpace(string path)
    {
        var directory = string.IsNullOrWhiteSpace(path) ? null : new DirectoryInfo(Path.GetFullPath(path));
        while (directory is not null && !directory.Exists)
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            return null;
        }

        return GetDiskFreeSpaceExW(directory.FullName, out var freeBytesAvailable, out _, out _)
            ? (long)Math.Min(freeBytesAvailable, long.MaxValue)
            : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(
        string directoryName,
        out ulong freeBytesAvailable,
        out ulong totalNumberOfBytes,
        out ulong totalNumberOfFreeBytes);

    // Deletes in-progress folders of this server's backups that WRSM itself named, in the mode folders WRSM itself uses.
    // Anything else, and any reparse point (a junction or link could lead outside the backup root), is left alone.
    private void RemoveStaleInProgressFolders(string backupRoot, string serverId)
    {
        var serverRoot = Path.Combine(backupRoot, serverId);
        if (!IsPlainDirectory(serverRoot))
        {
            return;
        }

        foreach (var mode in Enum.GetValues<ManualBackupMode>())
        {
            var modeRoot = Path.Combine(serverRoot, BackupLayout.ModeFolder(mode));
            if (!IsPlainDirectory(modeRoot))
            {
                continue;
            }

            foreach (var directory in SafeEnumerateDirectories(modeRoot))
            {
                var name = Path.GetFileName(directory);
                if (!BackupLayout.IsInProgress(name) ||
                    !BackupLayout.TryParseFolderTimestamp(name[..^BackupLayout.InProgressSuffix.Length], out _) ||
                    !IsPlainDirectory(directory))
                {
                    continue;
                }

                if (TryDeleteDirectory(directory))
                {
                    _logger.LogInformation("Removed the unfinished backup folder {Path} left by an interrupted run.", directory);
                }
            }
        }
    }

    private static bool IsPlainDirectory(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static ManualBackupRunResult IncompleteResult(CopyStats stats, string? backupId, bool hasWorld, bool? takenWhileRunning)
    {
        var details = stats.Skipped.ToList();
        if (stats.SkippedCount > details.Count)
        {
            details.Add($"... and {stats.SkippedCount - details.Count} more.");
        }

        // Only a database that kept changing: say that, rather than counting files that were never lost.
        var message = stats.UnstableFolderCount > 0 && stats.SkippedCount == stats.UnstableFolderCount
            ? $"Backup incomplete: {UnstableDatabaseMessage}"
            : $"Backup incomplete: {stats.SkippedCount} file(s) could not be copied while the server was running.";
        return new ManualBackupRunResult(
            false,
            message,
            "",
            string.Join(Environment.NewLine, details),
            backupId,
            Complete: false,
            SkippedFileCount: stats.SkippedCount,
            HasWorld: hasWorld,
            TakenWhileRunning: takenWhileRunning);
    }

    // Picks the stamp for a new backup folder. The stamp is strictly increasing in this process, and a stamp whose folder
    // (or in-progress folder) already exists, such as one left by another install of WRSM, is skipped.
    private static DateTimeOffset ReserveStamp(string modeRoot)
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var stamp = BackupLayout.NextBackupStamp();
            var path = Path.Combine(modeRoot, BackupLayout.FolderName(stamp));
            if (!Directory.Exists(path) && !Directory.Exists(path + BackupLayout.InProgressSuffix))
            {
                return stamp;
            }
        }

        throw new IOException($"No free backup folder name was found in {modeRoot}.");
    }

    private void CopyTrackedFile(
        string source,
        string destination,
        string relativePath,
        CopyStats stats,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(source))
        {
            return;
        }

        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            BeforeFileCopied?.Invoke(relativePath);
            stats.BytesCopied += CopyFileAllowingSharedAccess(source, destination);
            stats.FilesCopied++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !IsDiskFull(ex))
        {
            // A file the running server holds locked. A full disk is not one file's problem and ends the whole run.
            TryDeleteFile(destination);
            stats.Skip(relativePath, ex.Message);
        }
    }

    private void CopyTrackedTree(
        string gameDirectory,
        string workingDirectory,
        string[] relativeSegments,
        CopyStats stats,
        CancellationToken cancellationToken)
    {
        var source = Path.Combine(gameDirectory, Path.Combine(relativeSegments));
        if (!Directory.Exists(source))
        {
            return;
        }

        CopyTree(
            source,
            Path.Combine(workingDirectory, Path.Combine(relativeSegments)),
            string.Join('/', relativeSegments),
            stats,
            cancellationToken);
    }

    private void CopyTree(
        string source,
        string destination,
        string relativePath,
        CopyStats stats,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);

        string[] files;
        string[] directories;
        try
        {
            files = Directory.GetFiles(source);
            directories = Directory.GetDirectories(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stats.Skip(relativePath + "/", ex.Message);
            return;
        }

        if (BackupLayout.IsRocksDbFileSet(files.Select(static file => Path.GetFileName(file))))
        {
            CopyRocksDbFolder(source, destination, relativePath, stats, cancellationToken);
        }
        else
        {
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                CopyTrackedFile(file, Path.Combine(destination, name), $"{relativePath}/{name}", stats, cancellationToken);
            }
        }

        foreach (var directory in directories)
        {
            var name = Path.GetFileName(directory);
            CopyTree(directory, Path.Combine(destination, name), $"{relativePath}/{name}", stats, cancellationToken);
        }
    }

    // A running server flushes and compacts its database while it is copied, which leaves a copy of files that never
    // existed together. The folder is therefore copied against a snapshot of its files (names, sizes, write times) and the
    // copy is only kept when the folder still matches that snapshot afterwards; otherwise it is copied again.
    // A folder that keeps changing is recorded as skipped so the backup is marked incomplete.
    private void CopyRocksDbFolder(
        string source,
        string destination,
        string relativePath,
        CopyStats stats,
        CancellationToken cancellationToken)
    {
        CopyStats? last = null;
        for (var attempt = 1; attempt <= MaxStableCopyAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt > 1)
            {
                ClearFiles(destination);
            }

            var before = SnapshotFiles(source);
            if (before is null)
            {
                stats.Skip(relativePath + "/", "The database folder could not be listed.");
                return;
            }

            var attemptStats = new CopyStats();
            foreach (var name in before.Keys)
            {
                // RocksDB holds an empty, exclusively locked file named LOCK. It carries no data and is recreated on open.
                if (string.Equals(name, BackupLayout.RocksDbLockFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                CopyTrackedFile(
                    Path.Combine(source, name),
                    Path.Combine(destination, name),
                    $"{relativePath}/{name}",
                    attemptStats,
                    cancellationToken);
                AfterRocksDbFileCopied?.Invoke(relativePath, attempt);
            }

            var after = SnapshotFiles(source);
            if (after is not null && SnapshotsMatch(before, after))
            {
                stats.Add(attemptStats);
                return;
            }

            last = attemptStats;
        }

        // Keep the last copy so the incomplete backup is still inspectable, but never present it as consistent.
        stats.Add(last!);
        stats.Skip(relativePath + "/", UnstableDatabaseMessage, unstableFolder: true);
    }

    // Names, sizes and write times of the files directly in a database folder. LOCK is listed but carries no stamp: its
    // state changes with every open and it is never copied.
    private static Dictionary<string, FileStamp>? SnapshotFiles(string directory)
    {
        try
        {
            var snapshot = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                if (string.Equals(file.Name, BackupLayout.RocksDbLockFileName, StringComparison.OrdinalIgnoreCase))
                {
                    snapshot[file.Name] = default;
                    continue;
                }

                // A file that a compaction removed after the listing is simply not part of this snapshot: the other
                // snapshot of the pair then differs or, if the file stayed gone, so does the copy.
                if (TryReadStamp(file, out var stamp))
                {
                    snapshot[file.Name] = stamp;
                }
            }

            return snapshot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The size and write time of a file as it is right now. The entries of a directory listing lag behind for a file
    // the server holds open (a write-ahead log or manifest that is being appended to), so an append that happens while the
    // folder is copied would go unnoticed. The length is read from an open handle, which always reflects the data written
    // so far, and the write time is queried for the file itself instead of taken from the listing.
    private static bool TryReadStamp(FileInfo listed, out FileStamp stamp)
    {
        try
        {
            using var handle = File.OpenHandle(listed.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stamp = new FileStamp(RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(listed.FullName));
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            stamp = default;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held with an exclusive lock: the copy of this file fails and is reported on its own. The listing is the best
            // available description of it here.
            stamp = new FileStamp(listed.Length, listed.LastWriteTimeUtc);
            return true;
        }
    }

    private static bool SnapshotsMatch(Dictionary<string, FileStamp> before, Dictionary<string, FileStamp> after)
    {
        if (before.Count != after.Count)
        {
            return false;
        }

        foreach (var (name, stamp) in before)
        {
            if (!after.TryGetValue(name, out var other) || stamp != other)
            {
                return false;
            }
        }

        return true;
    }

    private static void ClearFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            File.Delete(file);
        }
    }

    // Opens the source with the most permissive share mode so files the running server keeps open for writing can
    // still be read. Files held with an exclusive lock still fail and are reported as skipped.
    private static long CopyFileAllowingSharedAccess(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush();
        return output.Length;
    }

    // Whether the SaveProfiles copied into a backup folder holds a world the game could load. IO problems count as no world:
    // a backup that cannot be inspected must not be counted on to be restorable.
    private bool DetectHasWorld(string backupDirectory, string saveProfiles, string? worldIslandId)
    {
        try
        {
            return BackupWorldInspector.SaveProfilesHaveWorld(saveProfiles, worldIslandId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Backup folder {Path} could not be checked for world data.", backupDirectory);
            return false;
        }
    }

    // Backups made before the world check was recorded carry no HasWorld; their folder is inspected once and remembered.
    private bool HasWorld(DirectoryInfo directory, BackupMetadata metadata, bool legacy)
    {
        if (metadata.HasWorld is { } recorded)
        {
            return recorded;
        }

        var stamp = directory.LastWriteTimeUtc;
        if (_worldCache.TryGetValue(directory.FullName, out var cached) && cached.LastWriteUtc == stamp)
        {
            return cached.HasWorld;
        }

        var contents = BackupContents.Locate(directory.FullName, metadata, legacy);
        var worldIslandId = metadata.WorldIslandId ?? BackupWorldInspector.ReadWorldIslandId(contents.ServerDescription);
        var hasWorld = DetectHasWorld(directory.FullName, contents.SaveProfiles, worldIslandId);
        _worldCache[directory.FullName] = (stamp, hasWorld);
        return hasWorld;
    }

    // Keeps the newest "keep" restorable backups of the mode (complete and holding a world) and, apart from them, the
    // newest UnrestorableKeep that are not, ordered by the time recorded in each backup (the folder name when none was
    // recorded) so a reused or reordered name never decides. A backup that cannot be restored therefore never takes the
    // place of one that can, and keep (at least one) always leaves the newest restorable backup. Protected backups (the
    // one just written and any backup a restore is reading from) are never deleted.
    private void PruneRetention(string backupRoot, string serverId, ManualBackupMode mode, IReadOnlySet<string> protectedBackupIds)
    {
        var keep = mode switch
        {
            ManualBackupMode.Hourly => _config.Backups.HourlyKeep,
            ManualBackupMode.Daily => _config.Backups.DailyKeep,
            _ => _config.Backups.SafetyKeep
        };
        if (keep <= 0)
        {
            return;
        }

        var modeFolder = BackupLayout.ModeFolder(mode);
        var modeRoot = Path.Combine(backupRoot, serverId, modeFolder);
        try
        {
            // In-progress folders are never candidates: the one this run is writing has its own cleanup.
            var candidates = Directory.GetDirectories(modeRoot)
                .Where(directory => !BackupLayout.IsInProgress(Path.GetFileName(directory)))
                .Select(directory => ReadRetentionCandidate(
                    directory,
                    BackupLayout.BuildId(serverId, modeFolder, Path.GetFileName(directory)),
                    protectedBackupIds))
                .OrderByDescending(candidate => candidate.CreatedAt)
                .ThenByDescending(candidate => candidate.Name, StringComparer.Ordinal)
                .ToList();

            var surplus = candidates.Where(candidate => candidate.Restorable).Skip(keep)
                .Concat(candidates.Where(candidate => !candidate.Restorable).Skip(UnrestorableKeep))
                .Where(candidate => !candidate.Protected)
                .ToList();
            var pruned = surplus.Count(candidate => TryDeleteDirectory(candidate.Path));
            if (pruned > 0)
            {
                _logger.LogInformation(
                    "Pruned {PrunedCount} {Mode} backup(s) for server {ServerId}; keeping the newest {Keep} restorable and {UnrestorableKeep} unrestorable.",
                    pruned,
                    mode,
                    serverId,
                    keep,
                    UnrestorableKeep);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Backup retention failed for {Mode} backups of server {ServerId}.", mode, serverId);
        }
    }

    private RetentionCandidate ReadRetentionCandidate(string path, string id, IReadOnlySet<string> protectedBackupIds)
    {
        var info = new DirectoryInfo(path);
        var metadata = BackupMetadata.Read(path, legacy: false);
        DateTimeOffset createdAt;
        if (metadata.CreatedAt is { } recorded)
        {
            createdAt = recorded;
        }
        else if (!BackupLayout.TryParseFolderTimestamp(info.Name, out createdAt))
        {
            createdAt = new DateTimeOffset(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
        }

        return new RetentionCandidate(
            path,
            info.Name,
            createdAt,
            metadata.Complete && HasWorld(info, metadata, legacy: false),
            protectedBackupIds.Contains(id));
    }

    private sealed record RetentionCandidate(string Path, string Name, DateTimeOffset CreatedAt, bool Restorable, bool Protected);

    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc);

    private static void DeleteDirectoryTree(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (UnauthorizedAccessException)
        {
            // Backups copied by older versions can carry the read-only attribute from the live files. The walk never
            // enters a junction or link, so nothing outside the folder is touched.
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(path, recursive: true);
        }
    }

    private bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                DeleteDirectoryTree(path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete backup folder {Path}.", path);
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private IReadOnlyList<ManualBackupEntry> ListBackups(string directory, string serverId)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        var entries = new List<ManualBackupEntry>();
        var serverRoot = Path.Combine(directory, serverId);
        foreach (var modeRoot in SafeEnumerateDirectories(serverRoot))
        {
            var modeFolder = Path.GetFileName(modeRoot);
            if (BackupLayout.TryParseModeFolder(modeFolder, out _))
            {
                AddEntries(entries, modeRoot, serverId, modeFolder.ToLowerInvariant());
            }
        }

        foreach (var legacyFolder in BackupLayout.LegacyFolders)
        {
            AddEntries(entries, Path.Combine(directory, legacyFolder), null, legacyFolder);
        }

        return entries
            .OrderByDescending(entry => entry.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
    }

    private void AddEntries(List<ManualBackupEntry> entries, string modeRoot, string? serverId, string modeFolder)
    {
        foreach (var backup in SafeEnumerateDirectories(modeRoot))
        {
            var info = new DirectoryInfo(backup);
            var id = BackupLayout.BuildId(serverId, modeFolder, info.Name);
            // A folder whose id the API would refuse (the mode folders of a server called "weekly") is not a legacy backup.
            if (BackupLayout.IsInProgress(info.Name) || (serverId is null && !BackupLayout.TryParseId(id, out _, out _)))
            {
                continue;
            }

            var location = new BackupLocation(
                id,
                serverId,
                modeFolder,
                info.Name,
                serverId is null);
            entries.Add(ReadEntry(info, location));
        }
    }

    private IEnumerable<string> SafeEnumerateDirectories(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            return Directory.GetDirectories(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Backup folder {Path} could not be listed.", directory);
            return [];
        }
    }

    private ManualBackupEntry ReadEntry(DirectoryInfo directory, BackupLocation location)
    {
        var metadata = BackupMetadata.Read(directory.FullName, location.Legacy);
        var mode = BackupLayout.TryParseModeFolder(location.ModeFolder, out var parsedMode)
            ? parsedMode.ToString()
            : metadata.Mode ?? location.ModeFolder;
        return new ManualBackupEntry(
            location.Id,
            directory.Name,
            directory.FullName,
            mode,
            metadata.CreatedAt ?? new DateTimeOffset(DateTime.SpecifyKind(directory.LastWriteTimeUtc, DateTimeKind.Utc)),
            metadata.Note,
            metadata.SourceProfile,
            metadata.SizeBytes ?? CalculateSize(directory),
            metadata.Complete,
            location.Legacy,
            metadata.ServerName,
            location.ServerId,
            HasWorld(directory, metadata, location.Legacy),
            metadata.TakenWhileRunning);
    }

    // Backups are immutable once written, so a directory's size only needs recomputing when its timestamp changes.
    private long CalculateSize(DirectoryInfo directory)
    {
        var stamp = directory.LastWriteTimeUtc;
        if (_sizeCache.TryGetValue(directory.FullName, out var cached) && cached.LastWriteUtc == stamp)
        {
            return cached.SizeBytes;
        }

        long total = 0;
        try
        {
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                total += file.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Backup folder {Path} could not be sized.", directory.FullName);
            return total;
        }

        _sizeCache[directory.FullName] = (stamp, total);
        return total;
    }

    private sealed class CopyStats
    {
        public int FilesCopied { get; set; }

        public long BytesCopied { get; set; }

        public int SkippedCount { get; private set; }

        // Database folders that changed while they were copied. Each one is also counted in SkippedCount.
        public int UnstableFolderCount { get; private set; }

        public List<string> Skipped { get; } = [];

        public void Skip(string relativePath, string reason, bool unstableFolder = false)
        {
            SkippedCount++;
            if (unstableFolder)
            {
                UnstableFolderCount++;
            }

            if (Skipped.Count < MaxRecordedSkippedFiles)
            {
                Skipped.Add($"{relativePath}: {reason}");
            }
        }

        public void Add(CopyStats other)
        {
            FilesCopied += other.FilesCopied;
            BytesCopied += other.BytesCopied;
            SkippedCount += other.SkippedCount;
            UnstableFolderCount += other.UnstableFolderCount;
            foreach (var entry in other.Skipped)
            {
                if (Skipped.Count >= MaxRecordedSkippedFiles)
                {
                    break;
                }

                Skipped.Add(entry);
            }
        }
    }

    private sealed class GateReleaser : IDisposable
    {
        private SemaphoreSlim? _gate;

        public GateReleaser(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _gate, null)?.Release();
        }
    }
}

public enum ManualBackupMode
{
    Hourly,
    Daily,
    Manual,
    PreUpdate,
    PreRestore
}

public enum BackupOperationOutcome
{
    Ok,
    Invalid,
    NotFound,
    Conflict,
    Failed
}

public enum BackupLookupStatus
{
    Found,
    Invalid,
    NotFound
}

internal sealed record BackupServerIdentity(string ServerId, string ServerName, string InstallDir);

public sealed record BackupLookup(BackupLookupStatus Status, string Message, string FullPath, ManualBackupEntry? Entry);

public sealed record BackupDeleteResult(BackupOperationOutcome Outcome, string Message);

public sealed record BackupDownloadResult(BackupOperationOutcome Outcome, string Message);

public sealed record ManualBackupState(
    string Directory,
    bool RunnerAvailable,
    string Runner,
    string TimeZoneId,
    string HourlyTaskName,
    string DailyTaskName,
    IReadOnlyList<ManualBackupEntry> Backups,
    string? RecoveryNotice = null,
    bool RecoveryBlocked = false);

public sealed record ManualBackupEntry(
    string Id,
    string Name,
    string FullPath,
    string Mode,
    DateTimeOffset? CreatedAt,
    string? Note,
    string? SourceProfile,
    long SizeBytes,
    bool Complete,
    bool Legacy,
    string? ServerName,
    string? ServerId,
    bool HasWorld = true,
    bool? TakenWhileRunning = null);

public sealed record ManualBackupRunResult(
    bool Success,
    string Message,
    string StandardOutput,
    string StandardError,
    string? BackupId = null,
    bool Complete = true,
    int SkippedFileCount = 0,
    bool NothingToBackUp = false,
    bool Conflict = false,
    bool HasWorld = true,
    bool? TakenWhileRunning = null);
