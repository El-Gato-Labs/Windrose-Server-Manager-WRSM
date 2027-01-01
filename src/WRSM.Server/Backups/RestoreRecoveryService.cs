using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Operations;

namespace WRSM.Server.Backups;

// What recovery found. Notice is shown to the admin; Blocked means starting the server, changing its configuration and
// restores must refuse until the install is repaired: the live world is missing and WRSM could not put it back, an
// interrupted restore's journal still has work pending, or the install could not be checked at all.
// BlocksBackups is the narrower subset that also stops backup runs: a backup is only unsafe when the install it would
// copy has no world (a good backup would be indistinguishable from a bad one and retention could prune the real ones),
// when WRSM cannot tell which data is the world and a person has to fix it, or when the install could not be checked.
// A journal that is merely waiting for the server to stop leaves the live data intact, so backups keep running.
public sealed record RestoreRecoveryStatus(string? Notice, bool Blocked, IReadOnlyList<string> Actions, bool BlocksBackups)
{
    public static RestoreRecoveryStatus Clean { get; } = new(null, false, [], false);
}

// A restore swaps live folders by renaming them, which is not atomic across items. If WRSM dies part way, the
// install can be left without its SaveProfiles folder (the game would then generate a brand new world) or with
// stray staged and replaced folders. This service repairs that, and only ever while the owned game is stopped.
//
// Callers must hold the backup lock around RecoverAsync so it never races a backup run, delete or restore.
public sealed class RestoreRecoveryService
{
    public const string AuditAction = "backups.restore.recovered";

    private const string AuditActor = "recovery";
    private const int MaxPasses = 3;
    private const int MaxAuditTargetLength = 200;

    private readonly WrsmConfig _config;
    private readonly IServerProcessManager? _processes;
    private readonly AuditLog? _audit;
    private readonly ILogger<RestoreRecoveryService> _logger;
    private int _mutations;
    private volatile string? _lastFailure;

    // Without a process manager WRSM cannot prove the game is stopped, so such an instance only inspects.
    public RestoreRecoveryService(
        WrsmConfig config,
        IServerProcessManager? processes = null,
        AuditLog? audit = null,
        ILogger<RestoreRecoveryService>? logger = null)
    {
        _config = config;
        _processes = processes;
        _audit = audit;
        _logger = logger ?? NullLogger<RestoreRecoveryService>.Instance;
    }

    // Read-only, for gating: whether it is safe to start the game or change its files. Never changes a file and never
    // probes processes. A valid restore journal with work pending, a missing world and a failed scan all report
    // Blocked, even while this process is itself mid-restore, so nothing can slip in between the steps of a swap.
    public RestoreRecoveryStatus Inspect()
    {
        return Inspect(gameDirectory: null);
    }

    // Same as Inspect for an explicit install, so a caller that fixed its target earlier is not moved by a server switch.
    public RestoreRecoveryStatus Inspect(string? gameDirectory)
    {
        var directory = ResolveGameDirectory(gameDirectory);
        if (directory is null)
        {
            return RestoreRecoveryStatus.Clean;
        }

        try
        {
            return Describe(BuildPlan(directory), unsafeReason: null, _lastFailure, actions: []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ScanFailed(ex);
        }
    }

    // Read-only, for the notice the admin sees. Reports nothing while this process is itself swapping or repairing, when
    // the staged and replaced folders exist on purpose. Never use this to decide whether something may proceed.
    public RestoreRecoveryStatus InspectForDisplay()
    {
        return Volatile.Read(ref _mutations) > 0 ? RestoreRecoveryStatus.Clean : Inspect();
    }

    // Repairs an interrupted restore when the game is stopped. The caller must hold the backup lock.
    public Task<RestoreRecoveryStatus> RecoverAsync(CancellationToken cancellationToken)
    {
        return RecoverAsync(gameDirectory: null, cancellationToken);
    }

    // Same as RecoverAsync for an explicit install, so a restore that fixed its target at the start repairs that install
    // even if the active server changed meanwhile.
    public async Task<RestoreRecoveryStatus> RecoverAsync(string? gameDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        gameDirectory = ResolveGameDirectory(gameDirectory);
        if (gameDirectory is null)
        {
            return RestoreRecoveryStatus.Clean;
        }

        using var mutation = BeginMutation();
        var actions = new List<string>();
        try
        {
            var plan = BuildPlan(gameDirectory);
            string? unsafeReason = null;
            string? failure = null;
            var attempted = false;
            if (plan.Steps.Count > 0)
            {
                unsafeReason = await FindReasonNotToRepairAsync(cancellationToken);
                if (unsafeReason is null)
                {
                    attempted = true;
                    for (var pass = 0; pass < MaxPasses && plan.Steps.Count > 0; pass++)
                    {
                        var current = plan;
                        // The repair never observes cancellation: a half-applied repair is worse than a finished one.
                        var result = await Task.Run(() => Execute(current), CancellationToken.None);
                        actions.AddRange(result.Done);
                        await AuditAsync(current, result);
                        if (result.Failure is not null)
                        {
                            failure = result.Failure;
                            _logger.LogError("Repairing an interrupted restore failed: {Failure}", result.Failure);
                            break;
                        }

                        plan = BuildPlan(gameDirectory);
                    }
                }
            }

            if (attempted)
            {
                _lastFailure = failure;
            }

            return Describe(plan, unsafeReason, failure ?? _lastFailure, actions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "WRSM could not check the install for an interrupted restore.");
            return ScanFailed(ex);
        }
    }

    // While a scope is open this process is deliberately creating staged and replaced folders, so Inspect stays quiet.
    internal IDisposable BeginMutation()
    {
        Interlocked.Increment(ref _mutations);
        return new MutationScope(this);
    }

    private string? ResolveGameDirectory(string? explicitGameDirectory)
    {
        var gameDirectory = explicitGameDirectory ?? _config.Operations.GameDirectory;
        return string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory) ? null : gameDirectory;
    }

    // Returns why the install must not be touched, or null when the owned game is confirmed stopped.
    private async Task<string?> FindReasonNotToRepairAsync(CancellationToken cancellationToken)
    {
        if (_processes is null)
        {
            return "WRSM cannot confirm that the server is stopped";
        }

        ManagedProcessSnapshot game;
        try
        {
            game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"WRSM could not determine whether the server is running ({ex.Message})";
        }

        return game.State switch
        {
            ManagedProcessState.Running or ManagedProcessState.Starting or ManagedProcessState.Stopping =>
                "the server is running and holds the save data open",
            ManagedProcessState.Unknown =>
                $"WRSM could not determine whether the server is running ({game.Detail})",
            _ => null
        };
    }

    // Test seam: called at the start of every scan of the install, so a test can make the scan fail.
    internal Action<string>? ScanProbe { get; set; }

    private Plan BuildPlan(string gameDirectory)
    {
        ScanProbe?.Invoke(gameDirectory);
        var plan = new Plan(gameDirectory);
        var journal = RestoreJournalStore.Read(gameDirectory);
        switch (journal.Status)
        {
            case RestoreJournalReadStatus.Valid:
                PlanFromJournal(plan, journal.Journal!);
                break;
            case RestoreJournalReadStatus.Invalid:
                plan.Findings.Add(
                    $"The restore journal at {plan.Relative(RestoreJournalStore.PathFor(gameDirectory))} cannot be used ({journal.Problem}), " +
                    "so WRSM cannot tell exactly what an interrupted restore changed. " +
                    $"Check the folders next to {string.Join('/', BackupLayout.SaveProfilesPath)} and delete the journal once the install looks right.");
                PlanFromNames(plan);
                break;
            default:
                if (File.Exists(RestoreJournalStore.TempPathFor(gameDirectory)))
                {
                    plan.Steps.Add(new RecoveryStep(
                        "Removed an unfinished restore journal write",
                        plan.Relative(RestoreJournalStore.TempPathFor(gameDirectory)),
                        () => File.Delete(RestoreJournalStore.TempPathFor(gameDirectory))));
                }

                PlanFromNames(plan);
                break;
        }

        return plan;
    }

    // Without a journal there is nothing to say which folder is which, so only unambiguous cases are repaired and
    // user data is never deleted: a lone replaced folder is put back, a stale staged copy is removed, everything
    // else is reported.
    private static void PlanFromNames(Plan plan)
    {
        foreach (var target in BackupLayout.RestoreTargets)
        {
            var live = Path.Combine(plan.GameDirectory, Path.Combine(target.Segments));
            var parent = Path.GetDirectoryName(live)!;
            if (!Directory.Exists(parent))
            {
                continue;
            }

            var name = Path.GetFileName(live);
            var liveExists = SwapIo.Exists(live, target.IsFile);
            var staged = live + BackupLayout.RestoringSuffix;
            var replaced = ListReplaced(parent, name, target.IsFile);
            var relativeLive = plan.Relative(live);
            var liveAvailable = liveExists;

            if (target.HoldsWorld && !liveExists && replaced.Count > 0)
            {
                plan.WorldMissing = true;
            }

            if (!liveExists && replaced.Count == 1)
            {
                var source = replaced[0];
                plan.Steps.Add(new RecoveryStep(
                    $"Put {plan.Relative(source)} back as {relativeLive}",
                    relativeLive,
                    () => SwapIo.Move(source, live, target.IsFile)));
                liveAvailable = true;
            }
            else if (!liveExists && replaced.Count > 1)
            {
                plan.Findings.Add(
                    $"{relativeLive} is missing and {replaced.Count} copies left by interrupted restores were found " +
                    $"({string.Join(", ", replaced.Select(Path.GetFileName))}), so WRSM cannot tell which one holds your data. " +
                    $"Rename the correct one to {name} (or delete the others) in {plan.Relative(parent)}.");
                if (target.HoldsWorld)
                {
                    plan.Blocked = true;
                }
            }

            if (SwapIo.Exists(staged, target.IsFile))
            {
                if (liveAvailable)
                {
                    plan.Steps.Add(new RecoveryStep(
                        $"Removed the unfinished restore copy {plan.Relative(staged)}",
                        relativeLive,
                        () => SwapIo.Delete(staged, target.IsFile)));
                }
                else
                {
                    plan.Findings.Add(
                        $"An unfinished restore copy was found at {plan.Relative(staged)} and {relativeLive} is missing. " +
                        "The copy is partial and safe to delete.");
                }
            }

            if (liveExists && replaced.Count > 0)
            {
                plan.Findings.Add(
                    $"Data replaced by an earlier restore is still on disk next to {relativeLive}: " +
                    $"{string.Join(", ", replaced.Select(Path.GetFileName))}. WRSM keeps it until you remove it; " +
                    "delete it once the server loads the right data.");
            }
        }
    }

    // The journal says exactly which items a restore was swapping, so the repair is unambiguous even when several
    // replaced folders exist. Swapping rolls every item back; Committing finishes deleting the replaced copies.
    private void PlanFromJournal(Plan plan, RestoreJournal journal)
    {
        plan.Subject = journal.BackupId;
        plan.JournalPending = true;
        var journalPath = RestoreJournalStore.PathFor(plan.GameDirectory);
        var unresolved = new List<string>();
        var units = journal.Units
            .Select(unit => new JournalItem(
                unit,
                RestoreJournalStore.ToFullPath(plan.GameDirectory, unit.Live),
                RestoreJournalStore.ToFullPath(plan.GameDirectory, unit.Staged),
                RestoreJournalStore.ToFullPath(plan.GameDirectory, unit.Replaced)))
            .ToList();
        if (journal.Phase == RestoreJournalPhase.Swapping)
        {
            units.Reverse();
        }

        foreach (var item in units)
        {
            var liveExists = SwapIo.Exists(item.Live, item.Unit.IsFile);
            var stagedExists = SwapIo.Exists(item.Staged, item.Unit.IsFile);
            var replacedExists = SwapIo.Exists(item.Replaced, item.Unit.IsFile);
            if (item.Unit.Live.Equals(string.Join('/', BackupLayout.SaveProfilesPath), StringComparison.OrdinalIgnoreCase) &&
                !liveExists)
            {
                plan.WorldMissing = true;
            }

            if (journal.Phase == RestoreJournalPhase.Committing)
            {
                PlanCommit(plan, item, liveExists, stagedExists, replacedExists, unresolved);
            }
            else
            {
                PlanRollback(plan, item, liveExists, stagedExists, replacedExists, unresolved);
            }
        }

        if (unresolved.Count == 0)
        {
            plan.Steps.Add(new RecoveryStep(
                $"Cleared the restore journal for {journal.BackupId}",
                plan.Relative(journalPath),
                () => RestoreJournalStore.Delete(plan.GameDirectory)));
        }
        else
        {
            plan.Findings.Add(
                $"The restore journal ({plan.Relative(journalPath)}) was kept because {string.Join(" ", unresolved)} " +
                "Fix the folders by hand, then delete the journal.");
            plan.NeedsManualFix = true;
            if (plan.WorldMissing)
            {
                plan.Blocked = true;
            }
        }
    }

    private static void PlanRollback(
        Plan plan,
        JournalItem item,
        bool live,
        bool staged,
        bool replaced,
        List<string> unresolved)
    {
        var unit = item.Unit;
        var label = plan.Relative(item.Live);
        var isFile = unit.IsFile;
        switch (live, staged, replaced)
        {
            case (true, true, false):
            case (false, true, false):
                // The item was never touched; only the staged copy is left.
                AddDeleteStaged(plan, item, label);
                break;
            case (false, true, true):
                AddPutBack(plan, item, label);
                AddDeleteStaged(plan, item, label);
                break;
            case (false, false, true):
                AddPutBack(plan, item, label);
                break;
            case (true, false, true):
                // The staged copy was already moved in. Move it out of the way, then put the previous data back.
                plan.Steps.Add(new RecoveryStep(
                    $"Moved the restored {unit.Label} out of the way",
                    label,
                    () => SwapIo.Move(item.Live, item.Staged, isFile)));
                AddPutBack(plan, item, label);
                AddDeleteStaged(plan, item, label);
                break;
            case (true, false, false) when !unit.HadLive:
                // The install had nothing here before the restore, so there is no previous data to put back: the
                // restored copy is the only thing the interrupted restore added, and removing it undoes the restore.
                plan.Steps.Add(new RecoveryStep(
                    $"Moved the restored {unit.Label} out of the way",
                    label,
                    () => SwapIo.Move(item.Live, item.Staged, isFile)));
                AddDeleteStaged(plan, item, label);
                break;
            case (true, true, true):
                unresolved.Add($"{label}, its staged copy and its replaced copy all exist, so WRSM cannot tell which to keep.");
                break;
        }
    }

    private static void PlanCommit(
        Plan plan,
        JournalItem item,
        bool live,
        bool staged,
        bool replaced,
        List<string> unresolved)
    {
        var label = plan.Relative(item.Live);
        if (!replaced)
        {
            return;
        }

        if (!live)
        {
            unresolved.Add($"{label} is missing, so the previous data at {plan.Relative(item.Replaced)} was not deleted.");
            return;
        }

        plan.Steps.Add(new RecoveryStep(
            $"Finished removing the replaced data at {plan.Relative(item.Replaced)}",
            label,
            () => SwapIo.Delete(item.Replaced, item.Unit.IsFile)));
        if (staged)
        {
            AddDeleteStaged(plan, item, label);
        }
    }

    private static void AddPutBack(Plan plan, JournalItem item, string label)
    {
        plan.Steps.Add(new RecoveryStep(
            $"Put {plan.Relative(item.Replaced)} back as {label}",
            label,
            () => SwapIo.Move(item.Replaced, item.Live, item.Unit.IsFile)));
    }

    private static void AddDeleteStaged(Plan plan, JournalItem item, string label)
    {
        plan.Steps.Add(new RecoveryStep(
            $"Removed the unfinished restore copy {plan.Relative(item.Staged)}",
            label,
            () => SwapIo.Delete(item.Staged, item.Unit.IsFile)));
    }

    private static List<string> ListReplaced(string parent, string name, bool isFile)
    {
        var prefix = name + BackupLayout.ReplacedMarker;
        var pattern = prefix + "*";
        var entries = isFile
            ? Directory.EnumerateFiles(parent, pattern, SearchOption.TopDirectoryOnly)
            : Directory.EnumerateDirectories(parent, pattern, SearchOption.TopDirectoryOnly);
        return entries
            .Where(path => Path.GetFileName(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private ExecuteResult Execute(Plan plan)
    {
        var done = new List<string>();
        foreach (var step in plan.Steps)
        {
            try
            {
                step.Execute();
                done.Add(step.Summary);
                _logger.LogWarning("Interrupted restore repaired: {Summary}.", step.Summary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new ExecuteResult(done, $"{step.Summary} failed: {ex.Message}");
            }
        }

        return new ExecuteResult(done, null);
    }

    private async Task AuditAsync(Plan plan, ExecuteResult result)
    {
        if (_audit is null)
        {
            return;
        }

        var target = plan.Subject ?? string.Join(", ", plan.Steps.Select(step => step.AuditTarget).Distinct());
        if (target.Length > MaxAuditTargetLength)
        {
            target = target[..MaxAuditTargetLength];
        }

        var message = result.Failure is null
            ? $"Recovered an interrupted restore: {string.Join("; ", result.Done)}."
            : $"Recovery of an interrupted restore failed: {result.Failure}" +
              (result.Done.Count > 0 ? $" Completed first: {string.Join("; ", result.Done)}." : "");
        try
        {
            await _audit.AppendAsync(
                new AuditEntry(DateTimeOffset.UtcNow, AuditActor, AuditAction, target, result.Failure is null, message, 0),
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The interrupted-restore repair could not be written to the audit log.");
        }
    }

    private static RestoreRecoveryStatus Describe(
        Plan plan,
        string? unsafeReason,
        string? failure,
        IReadOnlyList<string> actions)
    {
        var parts = new List<string>();
        if (plan.Steps.Count > 0)
        {
            var pending = string.Join("; ", plan.Steps.Select(step => step.Summary));
            if (unsafeReason is not null)
            {
                parts.Add(
                    $"An interrupted restore left the install unfinished (pending: {pending}). " +
                    $"WRSM did not repair it because {unsafeReason}.");
            }
            else if (failure is not null)
            {
                parts.Add(
                    $"An interrupted restore left the install unfinished (pending: {pending}). " +
                    $"WRSM tried to repair it but failed: {failure}");
            }
            else
            {
                parts.Add(
                    $"An interrupted restore left the install unfinished (pending: {pending}). " +
                    "WRSM repairs this automatically at startup and before every backup or restore while the server is stopped.");
            }
        }

        parts.AddRange(plan.Findings);

        // The world is gone and a copy of it is waiting: saving or restoring now would capture an install without
        // its world, and retention could then prune the good backups. A journal that is still on disk means a restore
        // has not finished: starting the game or editing its files now would act on a half-swapped install.
        var blocksBackups = plan.Blocked || (plan.WorldMissing && plan.Steps.Count > 0) || plan.NeedsManualFix;
        var blocked = blocksBackups || plan.JournalPending;
        if (blocked)
        {
            parts.Add(
                (blocksBackups
                    ? "Starting the server, changing its configuration, backups and restores are paused until the "
                    : "Starting the server, changing its configuration and restores are paused until the ") +
                (plan.JournalPending ? "interrupted restore is finished." : "save data is back in place."));
        }

        return new RestoreRecoveryStatus(parts.Count == 0 ? null : string.Join(' ', parts), blocked, actions, blocksBackups);
    }

    // A scan that fails cannot prove the install is intact, so everything that depends on it waits.
    private static RestoreRecoveryStatus ScanFailed(Exception ex)
    {
        return new RestoreRecoveryStatus(
            $"WRSM could not check the install for an interrupted restore: {ex.Message} " +
            "Starting the server, changing its configuration, backups and restores are paused until the install can be checked.",
            true,
            [],
            true);
    }

    private sealed class Plan
    {
        public Plan(string gameDirectory)
        {
            GameDirectory = gameDirectory;
        }

        public string GameDirectory { get; }

        public List<RecoveryStep> Steps { get; } = [];

        public List<string> Findings { get; } = [];

        // Several candidates for the missing world: nothing is repaired automatically.
        public bool Blocked { get; set; }

        // The world folder is missing while a copy of it exists.
        public bool WorldMissing { get; set; }

        // A valid restore journal is on disk: a restore started and has not been resolved.
        public bool JournalPending { get; set; }

        // The journal cannot be resolved automatically (its folders contradict each other), so a person has to fix them.
        public bool NeedsManualFix { get; set; }

        public string? Subject { get; set; }

        public string Relative(string path)
        {
            return RestoreJournalStore.ToRelative(GameDirectory, path);
        }
    }

    private sealed record RecoveryStep(string Summary, string AuditTarget, Action Execute);

    private sealed record ExecuteResult(IReadOnlyList<string> Done, string? Failure);

    private sealed record JournalItem(RestoreJournalUnit Unit, string Live, string Staged, string Replaced);

    private sealed class MutationScope : IDisposable
    {
        private RestoreRecoveryService? _owner;

        public MutationScope(RestoreRecoveryService owner)
        {
            _owner = owner;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } owner)
            {
                Interlocked.Decrement(ref owner._mutations);
            }
        }
    }
}

// Rename and delete helpers shared by the restore swap and the recovery that undoes an interrupted one.
internal static class SwapIo
{
    public static bool Exists(string path, bool isFile)
    {
        return isFile ? File.Exists(path) : Directory.Exists(path);
    }

    public static void Move(string from, string to, bool isFile)
    {
        if (isFile)
        {
            File.Move(from, to);
        }
        else
        {
            Directory.Move(from, to);
        }
    }

    public static void Delete(string path, bool isFile)
    {
        if (isFile)
        {
            File.Delete(path);
        }
        else if (Directory.Exists(path))
        {
            DeleteDirectory(path);
        }
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (UnauthorizedAccessException)
        {
            // Backups copied by older versions can carry the read-only attribute from the live files.
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(path, recursive: true);
        }
    }
}
