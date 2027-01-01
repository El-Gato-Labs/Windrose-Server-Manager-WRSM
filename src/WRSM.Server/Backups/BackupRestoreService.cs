using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WRSM.Server.Operations;

namespace WRSM.Server.Backups;

// Each flag acknowledges exactly one risk and bypasses only its own check: AllowIncomplete the incomplete backup,
// AllowOtherInstall a legacy backup taken from another (or an unrecorded) install, Force a backup whose world the game
// would not find (it would generate a new world).
public sealed record BackupRestoreRequest(
    string? Id,
    bool IncludeMods = false,
    bool AllowIncomplete = false,
    bool Force = false,
    bool AllowOtherInstall = false);

public sealed record BackupRestoreResult(BackupOperationOutcome Outcome, string Message, string? PreRestoreBackupId)
{
    public bool Success => Outcome == BackupOperationOutcome.Ok;
}

public sealed class BackupRestoreService
{
    private readonly ManualBackupService _backups;
    private readonly ServerOperationStore _operations;
    private readonly IServerProcessManager _processes;
    private readonly ILogger<BackupRestoreService> _logger;

    public BackupRestoreService(
        ManualBackupService backups,
        ServerOperationStore operations,
        IServerProcessManager processes,
        ILogger<BackupRestoreService>? logger = null)
    {
        _backups = backups;
        _operations = operations;
        _processes = processes;
        _logger = logger ?? NullLogger<BackupRestoreService>.Instance;
    }

    // Test seam: called with a name at each step after the pre-restore backup ("staged", "journal-written",
    // "moved-aside:<item>", "swapped:<item>", "swap-complete", "journal-committing", "commit-complete") so a test can
    // throw to simulate WRSM dying at exactly that point and then exercise interrupted-restore recovery on the real
    // on-disk state.
    internal Action<string>? Checkpoint { get; set; }

    public async Task<BackupRestoreResult> RestoreAsync(
        BackupRestoreRequest request,
        string actor,
        CancellationToken cancellationToken)
    {
        // The server and install are fixed here, once. The configuration is mutable (a server can be switched or
        // removed while the restore waits for its lock or copies), and a restore that re-read it would stage the backup,
        // take its pre-restore backup and repair from different installs.
        var target = _backups.GetActiveServer();
        var lookup = _backups.FindBackup(request.Id);
        if (lookup.Status != BackupLookupStatus.Found)
        {
            return Fail(
                lookup.Status == BackupLookupStatus.NotFound ? BackupOperationOutcome.NotFound : BackupOperationOutcome.Invalid,
                lookup.Message);
        }

        var entry = lookup.Entry!;
        if (!entry.Complete && !request.AllowIncomplete)
        {
            return Fail(
                BackupOperationOutcome.Conflict,
                "This backup is incomplete: some files could not be copied while the server was running. " +
                "Restore it anyway by setting allowIncomplete.");
        }

        if (!entry.Legacy && !string.Equals(entry.ServerId, target.ServerId, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(
                BackupOperationOutcome.Conflict,
                $"This backup belongs to server '{entry.ServerName ?? entry.ServerId}', not the active server. " +
                "Switch to that server before restoring it.");
        }

        var gameDirectory = target.InstallDir;
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            return Fail(BackupOperationOutcome.Conflict, "Windrose install folder is not configured or could not be found.");
        }

        // Legacy backups carry no server scope, so nothing but the install recorded in the backup says where it came from.
        // Only allowOtherInstall acknowledges this risk; force is the separate world check further down.
        if (entry.Legacy && !request.AllowOtherInstall && CheckLegacyInstall(lookup.FullPath, gameDirectory) is { } installProblem)
        {
            return Fail(BackupOperationOutcome.Conflict, installProblem);
        }

        if (!_operations.TryBeginOperation(ServerOperationKind.Restore, actor, out var operation))
        {
            return Fail(BackupOperationOutcome.Conflict, "A server operation is in progress.");
        }

        _operations.SetPhase(operation.Id, ServerOperationPhase.Restoring, $"Restore: restoring backup {entry.Id}");
        var maintenanceMode = _operations.GetState().MaintenanceMode;
        var result = Fail(BackupOperationOutcome.Failed, "Restore did not complete.");
        try
        {
            result = await RestoreUnderOperationAsync(request, entry, lookup.FullPath, target, cancellationToken);
            return result;
        }
        finally
        {
            _operations.CompleteOperation(operation.Id, result.Success, result.Message, maintenanceMode);
        }
    }

    private async Task<BackupRestoreResult> RestoreUnderOperationAsync(
        BackupRestoreRequest request,
        ManualBackupEntry entry,
        string backupPath,
        BackupServerIdentity target,
        CancellationToken cancellationToken)
    {
        var gameDirectory = target.InstallDir;
        using var exclusive = await _backups.AcquireExclusiveAsync(_backups.RestoreLockTimeout, cancellationToken);
        if (exclusive is null)
        {
            return Fail(
                BackupOperationOutcome.Conflict,
                "A backup, download or another restore is still running. Try again when it finishes.");
        }

        if (!Directory.Exists(backupPath))
        {
            return Fail(BackupOperationOutcome.NotFound, "Backup was not found.");
        }

        var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        if (game.State is ManagedProcessState.Running or ManagedProcessState.Starting or ManagedProcessState.Stopping)
        {
            return Fail(BackupOperationOutcome.Conflict, "Stop the server before restoring.");
        }

        if (game.State == ManagedProcessState.Unknown)
        {
            return Fail(
                BackupOperationOutcome.Conflict,
                $"Could not confirm the server is stopped; nothing was changed. WRSM could not determine whether the server is running ({game.Detail}). " +
                "Stop the server and confirm WRSM can detect it before restoring.");
        }

        // An earlier restore that was cut short is repaired before anything else reads or replaces the live data.
        var recovery = await _backups.Recovery.RecoverAsync(gameDirectory, cancellationToken);
        foreach (var action in recovery.Actions)
        {
            _operations.AppendLog($"Restore: repaired an interrupted earlier restore: {action}");
        }

        if (recovery.Blocked)
        {
            return Fail(BackupOperationOutcome.Conflict, recovery.Notice!);
        }

        var contents = BackupContents.Locate(backupPath, BackupMetadata.Read(backupPath, entry.Legacy), entry.Legacy);
        if (!Directory.Exists(contents.SaveProfiles))
        {
            return Fail(BackupOperationOutcome.Conflict, "The backup contains no save data to restore.");
        }

        // Only force acknowledges this risk (the game would generate a new world); allowOtherInstall does not.
        if (!request.Force)
        {
            string? worldProblem;
            try
            {
                worldProblem = CheckWorld(gameDirectory, contents);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(BackupOperationOutcome.Failed, $"The backup could not be inspected: {ex.Message}");
            }

            if (worldProblem is not null)
            {
                return Fail(BackupOperationOutcome.Conflict, worldProblem);
            }
        }

        _operations.AppendLog($"Restore: saving a pre-restore backup before restoring {entry.Id}");
        // The backup being restored is protected: when it is itself an old pre-restore backup, this very run would
        // otherwise be what prunes it. So are the restorable safety backups of an install that has no world to save: the
        // run then produces a backup that cannot be restored, and retention must not trade a good one for it.
        var protectedIds = new List<string> { entry.Id };
        if (!LiveInstallHoldsWorld(gameDirectory))
        {
            protectedIds.AddRange(FindRestorablePreRestoreBackups(target.ServerId));
        }

        var safety = await _backups.RunExclusiveAsync(ManualBackupMode.PreRestore, target, protectedIds, cancellationToken);
        var preRestoreBackupId = safety.BackupId;
        var installHadNoWorld = false;
        if (!safety.Success && !safety.NothingToBackUp)
        {
            // A complete copy of an install that holds no usable world (deleted, or ambiguous) lost nothing: every file
            // was saved, there is just no world in it to put back. That is exactly the install a restore is for, so it
            // must not stand in the way. An incomplete copy, or any other failure, still does.
            if (safety is not { Complete: true, HasWorld: false, BackupId: not null })
            {
                return Fail(
                    safety.BackupId is null ? BackupOperationOutcome.Failed : BackupOperationOutcome.Conflict,
                    $"Pre-restore backup failed, so nothing was changed. {safety.Message}",
                    preRestoreBackupId);
            }

            installHadNoWorld = true;
            _operations.AppendLog(
                $"Restore: the current install has no usable world to preserve; its remaining files were saved as {preRestoreBackupId}. Continuing.");
            _logger.LogWarning(
                "Restoring {BackupId} over an install with no usable world; the pre-restore backup {PreRestoreBackupId} holds no world.",
                entry.Id,
                preRestoreBackupId);
        }

        // The staged and replaced folders created below exist on purpose until the restore ends, so interrupted-restore
        // detection must not report them while this process is the one making them.
        using var swapScope = _backups.Recovery.BeginMutation();
        var units = PlanUnits(request, backupPath, contents, gameDirectory);
        _operations.AppendLog($"Restore: copying {entry.Id} next to the live data");
        try
        {
            await Task.Run(
                () =>
                {
                    foreach (var unit in units)
                    {
                        Stage(unit, cancellationToken);
                    }
                },
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            DiscardStaged(units);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiscardStaged(units);
            _logger.LogError(ex, "Restore of {BackupId} failed while staging; live data was not changed.", entry.Id);
            return Fail(
                BackupOperationOutcome.Failed,
                $"Restore failed while copying the backup, so nothing was changed: {ex.Message}",
                preRestoreBackupId);
        }

        // A single profile joins the ones that are kept, and the server picks its world from all of them. Only the staged
        // result shows whether that will still be the restored one.
        if (!request.Force && contents.SingleProfile is { } restoredProfile)
        {
            string? stagedProblem;
            try
            {
                stagedProblem = CheckStagedProfile(gameDirectory, contents, units, restoredProfile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                stagedProblem = $"The restored save data could not be inspected, so nothing was changed: {ex.Message}";
            }

            if (stagedProblem is not null)
            {
                DiscardStaged(units);
                return Fail(BackupOperationOutcome.Conflict, stagedProblem, preRestoreBackupId);
            }
        }

        Checkpoint?.Invoke("staged");

        // The journal records the swap before the first rename. If WRSM dies from here on, recovery reads it to put the
        // previous data back (or finish deleting it) instead of guessing from folder names. No journal means no swap.
        var journal = BuildJournal(entry.Id, gameDirectory, units, RestoreJournalPhase.Swapping);
        try
        {
            RestoreJournalStore.Write(gameDirectory, journal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiscardStaged(units);
            _logger.LogError(ex, "Restore of {BackupId} could not write its journal; live data was not changed.", entry.Id);
            return Fail(
                BackupOperationOutcome.Failed,
                $"Restore could not record its progress, so nothing was changed: {ex.Message}",
                preRestoreBackupId);
        }

        Checkpoint?.Invoke("journal-written");

        // From here on the live folders are being swapped. The swap is quick, never observes cancellation, and either
        // completes or restores the previous names, so a client disconnect cannot leave a half-restored install.
        _operations.AppendLog("Restore: swapping restored data into place");
        var swapError = SwapIn(units, out var rollbackErrors);
        if (swapError is null)
        {
            Checkpoint?.Invoke("swap-complete");

            // Every item is swapped. Record that before deleting anything, so a crash from here on is finished
            // forward instead of being rolled back over a partly deleted previous copy. If the record cannot be
            // written, the swap is undone like any other swap failure.
            swapError = TryWriteJournal(gameDirectory, journal with { Phase = RestoreJournalPhase.Committing });
            if (swapError is not null)
            {
                rollbackErrors = RollBack(units);
            }
        }

        if (swapError is not null)
        {
            DiscardStaged(units);
            _logger.LogError(swapError, "Restore of {BackupId} failed during the swap.", entry.Id);
            string message;
            if (rollbackErrors.Count == 0)
            {
                await TryDeleteJournalAsync(gameDirectory);
                message = $"Restore failed and the previous data was put back: {swapError.Message}";
            }
            else
            {
                // The journal stays so the next recovery finishes putting the previous data back.
                message = $"Restore failed and the previous data could not be fully put back: {swapError.Message} " +
                    $"Rollback problems: {string.Join(" ", rollbackErrors)} " +
                    "WRSM finishes putting it back before the next backup or restore once the server is stopped.";
            }

            return Fail(BackupOperationOutcome.Failed, message, preRestoreBackupId);
        }

        Checkpoint?.Invoke("journal-committing");
        var leftovers = await Task.Run(() => Commit(units), CancellationToken.None);
        Checkpoint?.Invoke("commit-complete");
        await TryDeleteJournalAsync(gameDirectory);

        var success = $"Restored backup {entry.Id}.";
        if (preRestoreBackupId is not null)
        {
            success += installHadNoWorld
                ? $" The install had no usable world, so pre-restore backup {preRestoreBackupId} holds its files as they were but needs force to be restored."
                : $" The previous state was saved as pre-restore backup {preRestoreBackupId}.";
        }

        if (leftovers.Count > 0)
        {
            success += $" The replaced data could not be removed and can be deleted manually: {string.Join("; ", leftovers)}.";
        }

        _logger.LogInformation("Restored backup {BackupId} (includeMods={IncludeMods}).", entry.Id, request.IncludeMods);
        return new BackupRestoreResult(BackupOperationOutcome.Ok, success, preRestoreBackupId);
    }

    // Returns a message when the backup would make the server generate a new world, otherwise null.
    private static string? CheckWorld(string gameDirectory, BackupContents contents)
    {
        var worldId = ReadRestoredWorldId(gameDirectory, contents);
        if (worldId is null)
        {
            return "The backup does not record a WorldIslandId, so WRSM cannot confirm the saved world matches. " +
                "Set force to restore it anyway.";
        }

        var world = BackupWorldInspector.FindWorld(contents.SaveProfiles, worldId);
        if (world.Path is null)
        {
            return $"ServerDescription.json points at world '{worldId}' but the backup's save data has no usable matching Worlds/{worldId} folder ({world.Error}) " +
                "so the server would generate a new world. Set force to restore it anyway.";
        }

        return null;
    }

    // The world the server will be told to load once the backup is restored.
    private static string? ReadRestoredWorldId(string gameDirectory, BackupContents contents)
    {
        var worldId = BackupWorldInspector.ReadWorldIslandId(contents.ServerDescription);
        if (worldId is null && !File.Exists(contents.ServerDescription))
        {
            // The backup carries no description, so the live one stays in place and decides which world loads.
            worldId = BackupWorldInspector.ReadWorldIslandId(
                Path.Combine(gameDirectory, Path.Combine(BackupLayout.ServerDescriptionPath)));
        }

        return worldId;
    }

    // Returns a message when the server would not load the restored profile's world, otherwise null.
    private static string? CheckStagedProfile(string gameDirectory, BackupContents contents, IReadOnlyList<SwapUnit> units, string profile)
    {
        var staged = units.Single(static unit => unit.SingleProfile is not null).Staged;
        var world = BackupWorldInspector.FindWorld(staged, ReadRestoredWorldId(gameDirectory, contents));
        if (world.Path is null)
        {
            return $"With the backup's profile '{profile}' next to the profiles this install already has, the server could not tell which world to load ({world.Error}) " +
                "Nothing was changed. Set force to restore it anyway.";
        }

        var loaded = Path.GetRelativePath(staged, world.Path).Split(Path.DirectorySeparatorChar)[0];
        return string.Equals(loaded, profile, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"The server would load its world from the profile '{loaded}' that this install already has, not from the backup's profile '{profile}'. " +
                "Nothing was changed. Set force to restore it anyway.";
    }

    // Whether the live SaveProfiles holds the world ServerDescription.json names, judged the way a backup of it will be
    // judged. Anything unreadable counts as no world: the caller only uses this to be careful.
    private static bool LiveInstallHoldsWorld(string gameDirectory)
    {
        try
        {
            var worldId = BackupWorldInspector.ReadWorldIslandId(
                Path.Combine(gameDirectory, Path.Combine(BackupLayout.ServerDescriptionPath)));
            return BackupWorldInspector.SaveProfilesHaveWorld(
                Path.Combine(gameDirectory, Path.Combine(BackupLayout.SaveProfilesPath)),
                worldId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The pre-restore backups of the server that can be restored as a world.
    private IEnumerable<string> FindRestorablePreRestoreBackups(string serverId)
    {
        return _backups.GetState().Backups
            .Where(backup =>
                backup.Complete &&
                backup.HasWorld &&
                string.Equals(backup.ServerId, serverId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(backup.Mode, nameof(ManualBackupMode.PreRestore), StringComparison.Ordinal))
            .Select(backup => backup.Id);
    }

    private static List<SwapUnit> PlanUnits(
        BackupRestoreRequest request,
        string backupPath,
        BackupContents contents,
        string gameDirectory)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var units = new List<SwapUnit>
        {
            CreateUnit(
                "save data",
                Path.Combine(gameDirectory, Path.Combine(BackupLayout.SaveProfilesPath)),
                contents.SaveProfiles,
                isFile: false,
                stamp,
                contents.SingleProfile)
        };

        var backupDescription = contents.ServerDescription;
        if (File.Exists(backupDescription))
        {
            units.Add(CreateUnit(
                "ServerDescription.json",
                Path.Combine(gameDirectory, Path.Combine(BackupLayout.ServerDescriptionPath)),
                backupDescription,
                isFile: true,
                stamp));
        }

        if (request.IncludeMods)
        {
            foreach (var modFolder in BackupLayout.ModFolderPaths)
            {
                var source = Path.Combine(backupPath, Path.Combine(modFolder));
                if (Directory.Exists(source))
                {
                    units.Add(CreateUnit(
                        string.Join('/', modFolder),
                        Path.Combine(gameDirectory, Path.Combine(modFolder)),
                        source,
                        isFile: false,
                        stamp));
                }
            }
        }

        return units;
    }

    private static SwapUnit CreateUnit(string label, string live, string source, bool isFile, string stamp, string? singleProfile = null)
    {
        var replaced = live + BackupLayout.ReplacedMarker + stamp;
        for (var index = 1; SwapIo.Exists(replaced, isFile) && index < 1000; index++)
        {
            replaced = $"{live}{BackupLayout.ReplacedMarker}{stamp}-{index}";
        }

        return new SwapUnit(label, live, source, live + BackupLayout.RestoringSuffix, replaced, isFile, singleProfile);
    }

    private static void Stage(SwapUnit unit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SwapIo.Delete(unit.Staged, unit.IsFile);
        Directory.CreateDirectory(Path.GetDirectoryName(unit.Live)!);

        if (unit.IsFile)
        {
            File.Copy(unit.Source, unit.Staged, overwrite: true);
            if (new FileInfo(unit.Staged).Length != new FileInfo(unit.Source).Length)
            {
                throw new IOException($"The copy of {unit.Label} does not match the backup.");
            }

            return;
        }

        if (unit.SingleProfile is { } profile)
        {
            StageProfile(unit, profile, cancellationToken);
            return;
        }

        CopyDirectory(unit.Source, unit.Staged, cancellationToken);
        var expected = Measure(unit.Source);
        var actual = Measure(unit.Staged);
        if (expected != actual)
        {
            throw new IOException(
                $"The copy of {unit.Label} does not match the backup ({actual.Files} of {expected.Files} files, {actual.Bytes} of {expected.Bytes} bytes).");
        }
    }

    // The backup holds one profile, so the staged save data is the live save data with only that profile exchanged. The
    // swap still replaces the whole folder, which keeps it one rename that recovery knows how to finish or undo.
    private static void StageProfile(SwapUnit unit, string profile, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(unit.Staged);
        if (Directory.Exists(unit.Live))
        {
            foreach (var file in Directory.GetFiles(unit.Live))
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Copy(file, Path.Combine(unit.Staged, Path.GetFileName(file)), overwrite: true);
            }

            foreach (var directory in Directory.GetDirectories(unit.Live))
            {
                var name = Path.GetFileName(directory);
                if (!string.Equals(name, profile, StringComparison.OrdinalIgnoreCase))
                {
                    CopyVerified(directory, Path.Combine(unit.Staged, name), $"the kept profile {name}", cancellationToken);
                }
            }
        }

        CopyVerified(Path.Combine(unit.Source, profile), Path.Combine(unit.Staged, profile), unit.Label, cancellationToken);
    }

    private static void CopyVerified(string source, string destination, string label, CancellationToken cancellationToken)
    {
        CopyDirectory(source, destination, cancellationToken);
        var expected = Measure(source);
        var actual = Measure(destination);
        if (expected != actual)
        {
            throw new IOException(
                $"The copy of {label} does not match its source ({actual.Files} of {expected.Files} files, {actual.Bytes} of {expected.Bytes} bytes).");
        }
    }

    private static void CopyDirectory(string source, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.GetDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)), cancellationToken);
        }
    }

    private static (int Files, long Bytes) Measure(string directory)
    {
        var files = 0;
        long bytes = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            files++;
            bytes += file.Length;
        }

        return (files, bytes);
    }

    // Moves each live item aside and the staged copy into its place. On any failure every completed rename is undone
    // in reverse order. Returns the failure, or null when every unit was swapped.
    private Exception? SwapIn(IReadOnlyList<SwapUnit> units, out List<string> rollbackErrors)
    {
        rollbackErrors = [];
        try
        {
            foreach (var unit in units)
            {
                if (SwapIo.Exists(unit.Live, unit.IsFile))
                {
                    SwapIo.Move(unit.Live, unit.Replaced, unit.IsFile);
                    unit.LiveMovedAside = true;
                    Checkpoint?.Invoke($"moved-aside:{unit.Label}");
                }

                SwapIo.Move(unit.Staged, unit.Live, unit.IsFile);
                unit.StagedMovedIn = true;
                Checkpoint?.Invoke($"swapped:{unit.Label}");
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            rollbackErrors = RollBack(units);
            return ex;
        }
    }

    // Undoes every completed rename in reverse order. Returns what could not be put back.
    private static List<string> RollBack(IReadOnlyList<SwapUnit> units)
    {
        var rollbackErrors = new List<string>();
        foreach (var unit in units.Reverse())
        {
            try
            {
                if (unit.StagedMovedIn)
                {
                    SwapIo.Move(unit.Live, unit.Staged, unit.IsFile);
                    unit.StagedMovedIn = false;
                }

                if (unit.LiveMovedAside)
                {
                    SwapIo.Move(unit.Replaced, unit.Live, unit.IsFile);
                    unit.LiveMovedAside = false;
                }
            }
            catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException)
            {
                rollbackErrors.Add($"{unit.Label}: {rollbackEx.Message} (previous data is at {unit.Replaced})");
            }
        }

        return rollbackErrors;
    }

    private static RestoreJournal BuildJournal(
        string backupId,
        string gameDirectory,
        IReadOnlyList<SwapUnit> units,
        RestoreJournalPhase phase)
    {
        return new RestoreJournal(
            RestoreJournal.CurrentVersion,
            backupId,
            DateTimeOffset.UtcNow,
            phase,
            units
                .Select(unit => new RestoreJournalUnit(
                    unit.Label,
                    RestoreJournalStore.ToRelative(gameDirectory, unit.Live),
                    RestoreJournalStore.ToRelative(gameDirectory, unit.Staged),
                    RestoreJournalStore.ToRelative(gameDirectory, unit.Replaced),
                    unit.IsFile,
                    HadLive: SwapIo.Exists(unit.Live, unit.IsFile)))
                .ToArray());
    }

    // Returns the failure, or null when the journal was written.
    private static Exception? TryWriteJournal(string gameDirectory, RestoreJournal journal)
    {
        try
        {
            RestoreJournalStore.Write(gameDirectory, journal);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex;
        }
    }

    // A journal that outlives its restore is cleared by recovery, which sees a finished install. Until then it counts as an
    // unresolved restore (starting the server and config edits wait), so recovery is asked right away instead of at the next
    // startup or backup.
    private async Task TryDeleteJournalAsync(string gameDirectory)
    {
        try
        {
            RestoreJournalStore.Delete(gameDirectory);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove the restore journal; asking recovery to clear it.");
        }

        var recovery = await _backups.Recovery.RecoverAsync(gameDirectory, CancellationToken.None);
        foreach (var action in recovery.Actions)
        {
            _operations.AppendLog($"Restore: {action}");
        }
    }

    // Returns why a legacy backup must not be restored here, or null when it came from this install.
    private static string? CheckLegacyInstall(string backupPath, string gameDirectory)
    {
        var recorded = BackupMetadata.Read(backupPath, legacy: true).InstallDir;
        if (string.IsNullOrWhiteSpace(recorded))
        {
            return "This backup does not record which install it was taken from. Resend with allowOtherInstall to restore it here.";
        }

        return SameInstall(recorded, gameDirectory)
            ? null
            : $"This backup was taken from a different install ({recorded}). Resend with allowOtherInstall to restore it here.";
    }

    private static bool SameInstall(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // Removes the replaced copies of the old live data. Returns the paths that could not be removed.
    private List<string> Commit(IReadOnlyList<SwapUnit> units)
    {
        var leftovers = new List<string>();
        foreach (var unit in units.Where(candidate => candidate.LiveMovedAside))
        {
            try
            {
                SwapIo.Delete(unit.Replaced, unit.IsFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove replaced restore data at {Path}.", unit.Replaced);
                leftovers.Add(unit.Replaced);
            }
        }

        return leftovers;
    }

    private void DiscardStaged(IEnumerable<SwapUnit> units)
    {
        foreach (var unit in units)
        {
            try
            {
                SwapIo.Delete(unit.Staged, unit.IsFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove staged restore data at {Path}.", unit.Staged);
            }
        }
    }

    private static BackupRestoreResult Fail(BackupOperationOutcome outcome, string message, string? preRestoreBackupId = null)
    {
        return new BackupRestoreResult(outcome, message, preRestoreBackupId);
    }

    private sealed class SwapUnit
    {
        public SwapUnit(string label, string live, string source, string staged, string replaced, bool isFile, string? singleProfile)
        {
            Label = label;
            Live = live;
            Source = source;
            Staged = staged;
            Replaced = replaced;
            IsFile = isFile;
            SingleProfile = singleProfile;
        }

        public string Label { get; }

        public string Live { get; }

        public string Source { get; }

        public string Staged { get; }

        public string Replaced { get; }

        public bool IsFile { get; }

        // Set when Source holds only this profile of the save data; the live folder's other profiles are kept.
        public string? SingleProfile { get; }

        public bool LiveMovedAside { get; set; }

        public bool StagedMovedIn { get; set; }
    }
}
