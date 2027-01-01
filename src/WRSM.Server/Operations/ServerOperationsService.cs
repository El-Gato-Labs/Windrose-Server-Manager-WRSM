using System.Diagnostics;
using WRSM.Server.Audit;
using WRSM.Server.Backups;
using WRSM.Server.Config;

namespace WRSM.Server.Operations;

public sealed class ServerOperationsService
{
    private readonly IServerProcessManager _processes;
    private readonly ServerOperationStore _store;
    private readonly AuditLog _audit;
    private readonly WrsmConfig? _config;
    private readonly ISteamCmdInstaller? _steamCmdInstaller;
    private readonly IManualBackupRunner? _backups;
    private readonly RestoreRecoveryService? _restoreRecovery;

    // The message of an operation refused because another one holds the slot. Nothing was done; callers that can wait
    // (a scheduled restart) use IsBusyRejection to try again later instead of treating it as a failure.
    public const string BusyMessage = "Another server operation is already active.";

    // How long the backup before an update waits for another backup, a restore or a download to release the backup lock.
    internal TimeSpan PreUpdateBackupLockTimeout { get; set; } = TimeSpan.FromMinutes(2);

    public ServerOperationsService(
        IServerProcessManager processes,
        ServerOperationStore store,
        AuditLog audit,
        WrsmConfig? config = null,
        ISteamCmdInstaller? steamCmdInstaller = null,
        IManualBackupRunner? backups = null,
        RestoreRecoveryService? restoreRecovery = null)
    {
        _processes = processes;
        _store = store;
        _audit = audit;
        _config = config;
        _steamCmdInstaller = steamCmdInstaller;
        _backups = backups;
        _restoreRecovery = restoreRecovery;
    }

    // expectedServerId, when given, is the server the caller confirmed the action for. The operation begins only if it
    // is still the active server at the moment the slot is granted; otherwise ActiveServerChangedException is thrown
    // and nothing is started.
    public Task<ServerOperationSnapshot> StartAsync(string actor, CancellationToken cancellationToken, string? expectedServerId = null)
    {
        return RunAsync(
            ServerOperationKind.Start,
            actor,
            maintenanceModeAfterSuccess: false,
            async (operation, ct) =>
            {
                // Fail before touching the dashboard: nothing is started while any Windrose server is alive.
                await EnsureGameNotRunningAsync(ct);
                await EnsureNoForeignServerAsync(ct);
                await StartDashboardAndGameAsync(operation, ct);
            },
            cancellationToken,
            expectedServerId);
    }

    public Task<ServerOperationSnapshot> StopAsync(string actor, CancellationToken cancellationToken, string? expectedServerId = null)
    {
        return RunAsync(
            ServerOperationKind.Stop,
            actor,
            maintenanceModeAfterSuccess: true,
            async (operation, ct) =>
            {
                // The intent is recorded before anything is stopped: once the game exits, the watchdog must see an
                // intended stop, whatever happens to the rest of this operation.
                _store.SetMaintenanceMode(true);
                _store.SetPhase(operation.Id, ServerOperationPhase.Stopping, "Stopping game server.");
                await _processes.StopAsync(ManagedProcessKind.Game, _store.AppendLog, ct);

                // A full stop takes the dashboard down with the game. A restart does not: the dashboard outlives it.
                await StopWindrosePlusDashboardIfRunningAsync(operation, ct);
            },
            cancellationToken,
            expectedServerId);
    }

    public Task<ServerOperationSnapshot> RestartAsync(
        string actor,
        bool updateFirst,
        CancellationToken cancellationToken,
        string? expectedServerId = null)
    {
        return RunAsync(
            updateFirst ? ServerOperationKind.RestartWithUpdate : ServerOperationKind.Restart,
            actor,
            maintenanceModeAfterSuccess: false,
            async (operation, ct) =>
            {
                var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, ct);
                if (game.State == ManagedProcessState.Unknown)
                {
                    // A server that cannot be told apart from "stopped" is not skipped over: nothing is stopped or
                    // started until it is known what is running.
                    await RefuseUnconfirmedStoppedAsync(game, ct);
                }

                if (updateFirst)
                {
                    // SteamCMD is made ready while the server still runs: a download that fails must not leave it down.
                    // A restart that is refused anyway (another server owns the PC) does not download it.
                    await EnsureNoForeignServerAsync(ct);
                    await EnsureSteamCmdInstalledAsync(ct);
                }

                if (game.State == ManagedProcessState.Running)
                {
                    _store.SetPhase(operation.Id, ServerOperationPhase.Stopping, "Stopping game server.");
                    await _processes.StopAsync(ManagedProcessKind.Game, _store.AppendLog, ct);
                }
                else
                {
                    _store.AppendLog("Game server is not running; skipping the stop step.");
                }

                await EnsureNoForeignServerAsync(ct);

                if (updateFirst)
                {
                    var backupFailure = await RunPreUpdateBackupAsync(operation, ct);
                    if (backupFailure is not null)
                    {
                        // The server was stopped for the update, so bring it back before reporting the failure.
                        try
                        {
                            await StartDashboardAndGameAsync(operation, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            throw new InvalidOperationException(
                                $"Pre-update backup failed: {backupFailure}. Update cancelled and the server could not be restarted: {ex.Message}");
                        }

                        throw new InvalidOperationException(
                            $"Pre-update backup failed: {backupFailure}. Server restarted without updating.");
                    }

                    _store.SetPhase(operation.Id, ServerOperationPhase.Updating, "Updating game server.");
                    try
                    {
                        await _processes.RunSteamUpdateAsync(validate: true, _store.AppendLog, ct);
                    }
                    catch (ChildProcessStillRunningException ex)
                    {
                        // SteamCMD may still be replacing files, so the game must not be started from them.
                        throw new ChildProcessStillRunningException(
                            $"Update failed: {ex.Message.TrimEnd('.')}; the server was left stopped.");
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        // Same as a failed backup: the server was only stopped for the update. A cancelled operation
                        // (WRSM shutting down) is left stopped, because nothing may start the game then.
                        var updateFailure = ex.Message.TrimEnd('.');
                        try
                        {
                            await StartDashboardAndGameAsync(operation, ct);
                        }
                        catch (Exception startFailure) when (startFailure is not OperationCanceledException)
                        {
                            throw new InvalidOperationException(
                                $"Update failed: {updateFailure}; the server could not be restarted: {startFailure.Message}");
                        }

                        throw new InvalidOperationException(
                            $"Update failed: {updateFailure}; server restarted without updating.");
                    }
                }

                await StartDashboardAndGameAsync(operation, ct);
            },
            cancellationToken,
            expectedServerId);
    }

    public Task<ServerOperationSnapshot> UpdateWhileStoppedAsync(
        string actor,
        bool startAfterUpdate,
        CancellationToken cancellationToken,
        string? expectedServerId = null)
    {
        return RunAsync(
            ServerOperationKind.UpdateWhileStopped,
            actor,
            maintenanceModeAfterSuccess: !startAfterUpdate,
            async (operation, ct) =>
            {
                var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, ct);
                if (game.State == ManagedProcessState.Running)
                {
                    throw new InvalidOperationException("Stop the server before updating.");
                }

                await EnsureNoUnreadableServerAsync(game, ct);

                if (startAfterUpdate)
                {
                    await EnsureNoForeignServerAsync(ct);
                }

                var backupFailure = await RunPreUpdateBackupAsync(operation, ct);
                if (backupFailure is not null)
                {
                    throw new InvalidOperationException($"Pre-update backup failed: {backupFailure}. Update cancelled.");
                }

                _store.SetPhase(operation.Id, ServerOperationPhase.Updating, "Updating game server.");
                await EnsureSteamCmdInstalledAsync(ct);
                await _processes.RunSteamUpdateAsync(validate: true, _store.AppendLog, ct);

                if (startAfterUpdate)
                {
                    await StartDashboardAndGameAsync(operation, ct);
                }
            },
            cancellationToken,
            expectedServerId);
    }

    // Whether another operation holds the slot right now. A caller that checks this first still has to handle a busy
    // rejection: the slot can be taken between the check and its own request.
    public bool IsOperationActive => _store.GetState().ActiveOperation is not null;

    // How often WRSM has started the game. A caller that waits can tell from it whether the game was started meanwhile.
    public long GameStartCount => _store.GetGameStartCount();

    public static bool IsBusyRejection(ServerOperationSnapshot operation)
    {
        return !operation.Success && string.Equals(operation.Message, BusyMessage, StringComparison.Ordinal);
    }

    private async Task EnsureGameNotRunningAsync(CancellationToken cancellationToken)
    {
        var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        if (game.State == ManagedProcessState.Running)
        {
            throw new InvalidOperationException(StartGuardMessages.AlreadyRunning(game.ProcessId));
        }
    }

    // A server process whose location cannot be read may be this install's, so SteamCMD must not rewrite the
    // install under it. A server that is plainly elsewhere does not matter here.
    private async Task EnsureNoUnreadableServerAsync(ManagedProcessSnapshot game, CancellationToken cancellationToken)
    {
        if (game.State != ManagedProcessState.Unknown)
        {
            return;
        }

        var foreign = await _processes.FindForeignGameProcessesAsync(cancellationToken);
        var unreadable = foreign.FirstOrDefault(process => string.IsNullOrWhiteSpace(process.ExecutablePath));
        if (unreadable is not null)
        {
            throw new InvalidOperationException(
                $"A Windrose server process is running whose location could not be read (PID {unreadable.ProcessId}). " +
                "Stop it before updating.");
        }
    }

    // Always throws. A foreign process, when there is one, names itself; otherwise the process manager's own detail says
    // why the state is unknown.
    private async Task RefuseUnconfirmedStoppedAsync(ManagedProcessSnapshot game, CancellationToken cancellationToken)
    {
        await EnsureNoForeignServerAsync(cancellationToken);
        var detail = string.IsNullOrWhiteSpace(game.Detail) ? "the process state could not be determined" : game.Detail.TrimEnd('.');
        throw new InvalidOperationException($"Could not confirm the server is stopped: {detail}.");
    }

    private async Task EnsureNoForeignServerAsync(CancellationToken cancellationToken)
    {
        var foreign = await _processes.FindForeignGameProcessesAsync(cancellationToken);
        if (foreign.Count > 0)
        {
            throw new InvalidOperationException(StartGuardMessages.ForeignServerRunning(foreign[0]));
        }
    }

    private async Task StartDashboardAndGameAsync(ServerOperationSnapshot operation, CancellationToken cancellationToken)
    {
        // An interrupted restore can leave R5/Saved/SaveProfiles missing; starting then makes the game generate a
        // brand-new world, so refuse until the restore is resolved.
        var recovery = _restoreRecovery?.Inspect();
        if (recovery is { Blocked: true })
        {
            throw new InvalidOperationException(
                $"The server was not started because an interrupted restore must be resolved first. {recovery.Notice}");
        }

        _store.SetPhase(operation.Id, ServerOperationPhase.StartingWindrosePlus, "Starting WindrosePlus dashboard.");
        await StartWindrosePlusDashboardIfConfiguredAsync(cancellationToken);

        _store.SetPhase(operation.Id, ServerOperationPhase.StartingGame, "Starting game server.");
        await _processes.StartAsync(ManagedProcessKind.Game, _store.AppendLog, cancellationToken);

        // The process manager returns once the game was confirmed alive, so from here an exit is a crash.
        _store.RecordGameStarted();
    }

    // Backs up the world before SteamCMD can touch the install. Returns null when the backup succeeded or
    // there is nothing to back up, otherwise the failure message. Callers decide how a failure is reported.
    private async Task<string?> RunPreUpdateBackupAsync(ServerOperationSnapshot operation, CancellationToken cancellationToken)
    {
        var gameDirectory = _config?.Operations.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDirectory) ||
            !Directory.Exists(Path.Combine(gameDirectory, "R5", "Saved")))
        {
            _store.AppendLog("No existing save data; skipping pre-update backup.");
            return null;
        }

        if (_backups is null)
        {
            return "the backup runner is not available";
        }

        _store.SetPhase(operation.Id, ServerOperationPhase.Updating, "Creating pre-update backup.");
        ManualBackupRunResult result;
        try
        {
            // The server is already stopped and this operation holds the slot, so a backup lock that stays busy (a
            // backup download can hold it for half an hour) must end the wait rather than keep the server down.
            result = await _backups.RunAsync(ManualBackupMode.PreUpdate, PreUpdateBackupLockTimeout, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message.TrimEnd('.');
        }

        if (!result.Success)
        {
            // A finished backup that found no world save, or nothing to copy at all, leaves nothing for the update
            // to destroy. An incomplete backup, or any other failure, still stops the update.
            if (result is { Complete: true, HasWorld: false } or { NothingToBackUp: true })
            {
                _store.AppendLog("No world save data; skipping pre-update backup.");
                return null;
            }

            // The callers append their own full stop.
            return result.Message.TrimEnd('.');
        }

        _store.AppendLog(result.Message);
        return null;
    }

    private async Task EnsureSteamCmdInstalledAsync(CancellationToken cancellationToken)
    {
        if (_steamCmdInstaller is null)
        {
            return;
        }

        await _steamCmdInstaller.EnsureInstalledAsync(_store.AppendLog, cancellationToken);
    }

    // A dashboard that is known to be running is stopped, then confirmed gone. One that may be running but cannot be
    // inspected is reported as unconfirmed rather than skipped, because the stop must not claim success while it keeps
    // serving. One that is Stopped, or that nothing is configured to detect, is left alone. The game has already
    // exited, so every failure here says so.
    private async Task StopWindrosePlusDashboardIfRunningAsync(
        ServerOperationSnapshot operation,
        CancellationToken cancellationToken)
    {
        var dashboard = await _processes.GetProcessAsync(ManagedProcessKind.WindrosePlusDashboard, cancellationToken);
        if (dashboard.State == ManagedProcessState.Running)
        {
            _store.SetPhase(operation.Id, ServerOperationPhase.Stopping, "Stopping WindrosePlus dashboard.");
            try
            {
                await _processes.StopAsync(ManagedProcessKind.WindrosePlusDashboard, _store.AppendLog, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A dashboard that exited by itself between the probe and the stop is a stopped dashboard.
                if (await IsDashboardStoppedAsync(cancellationToken))
                {
                    _store.AppendLog("WindrosePlus dashboard exited on its own before it could be stopped.");
                    return;
                }

                throw new InvalidOperationException(
                    $"The game server was stopped, but the WindrosePlus dashboard could not be stopped: {ex.Message}",
                    ex);
            }

            dashboard = await _processes.GetProcessAsync(ManagedProcessKind.WindrosePlusDashboard, cancellationToken);
            if (dashboard.State == ManagedProcessState.Running)
            {
                throw new InvalidOperationException(
                    "The game server was stopped, but the WindrosePlus dashboard is still running " +
                    $"(PID {dashboard.ProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}).");
            }
        }

        if (dashboard.State == ManagedProcessState.Unknown &&
            dashboard.Detail == WindowsServerProcessManager.UnreadableDashboardProcessDetail)
        {
            throw new InvalidOperationException(
                "The game server was stopped, but the WindrosePlus dashboard could not be confirmed stopped: " +
                dashboard.Detail.TrimEnd('.') + ".");
        }
    }

    private async Task<bool> IsDashboardStoppedAsync(CancellationToken cancellationToken)
    {
        try
        {
            var dashboard = await _processes.GetProcessAsync(ManagedProcessKind.WindrosePlusDashboard, cancellationToken);
            return dashboard.State == ManagedProcessState.Stopped;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private Task StartWindrosePlusDashboardIfConfiguredAsync(CancellationToken cancellationToken)
    {
        // WindrosePlus may have been installed since the server was registered.
        if (_config is not null && WrsmConfigStore.RefreshActiveWindrosePlusLauncher(_config))
        {
            _store.AppendLog($"Found the WindrosePlus dashboard launcher at {_config.Operations.WindrosePlusLauncher}.");
        }

        if (_config is not null &&
            string.IsNullOrWhiteSpace(_config.Operations.WindrosePlusLauncher))
        {
            _store.AppendLog("WindrosePlus dashboard launcher is not configured; skipping dashboard start.");
            return Task.CompletedTask;
        }

        return _processes.StartAsync(
            ManagedProcessKind.WindrosePlusDashboard,
            _store.AppendLog,
            cancellationToken);
    }

    private async Task<ServerOperationSnapshot> RunAsync(
        ServerOperationKind kind,
        string actor,
        bool maintenanceModeAfterSuccess,
        Func<ServerOperationSnapshot, CancellationToken, Task> operationBody,
        CancellationToken cancellationToken,
        string? expectedServerId = null)
    {
        var previousMaintenanceMode = _store.GetState().MaintenanceMode;
        var watch = Stopwatch.StartNew();
        ServerOperationSnapshot? slot;
        OperationBeginResult begin;
        if (expectedServerId is null)
        {
            begin = _store.TryBeginOperation(kind, actor, out var begun)
                ? OperationBeginResult.Started
                : OperationBeginResult.Busy;
            slot = begun;
        }
        else
        {
            if (_config is null)
            {
                throw new InvalidOperationException("The active server cannot be verified without the WRSM configuration.");
            }

            // Checked under the store's slot lock: a server switch only applies while it holds the slot, so the
            // active server cannot change between this check and the operation starting.
            begin = _store.TryBeginOperation(kind, actor, () => ActiveServerIdentity.Matches(_config, expectedServerId), out slot);
        }

        if (begin == OperationBeginResult.PreconditionFailed)
        {
            watch.Stop();
            await _audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    actor,
                    $"server.{kind}",
                    "server",
                    false,
                    ActiveServerIdentity.ChangedMessage,
                    watch.ElapsedMilliseconds),
                CancellationToken.None);
            throw new ActiveServerChangedException();
        }

        if (begin == OperationBeginResult.Busy)
        {
            watch.Stop();
            var now = DateTimeOffset.UtcNow;
            var conflictMessage = BusyMessage;
            var rejected = new ServerOperationSnapshot(
                Guid.NewGuid(),
                kind,
                ServerOperationPhase.Failed,
                actor,
                now,
                now,
                false,
                conflictMessage);
            await _audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    actor,
                    $"server.{kind}",
                    "server",
                    false,
                    conflictMessage,
                    watch.ElapsedMilliseconds),
                CancellationToken.None);
            return rejected;
        }

        var operation = slot ?? throw new InvalidOperationException("The operation slot was granted without an operation.");
        var success = false;
        var mustStayStopped = false;
        var message = $"{kind} failed.";
        var finishedAt = DateTimeOffset.UtcNow;

        try
        {
            await operationBody(operation, cancellationToken);
            success = true;
            message = $"{kind} completed.";
        }
        catch (Exception ex)
        {
            message = ex.Message;
            // Auto Restart must not do what the operation itself refused to do.
            mustStayStopped = ex is ChildProcessStillRunningException;
        }
        finally
        {
            watch.Stop();
            finishedAt = DateTimeOffset.UtcNow;
            await RefreshProcessSnapshotsAsync();
            _store.CompleteOperation(
                operation.Id,
                success,
                message,
                success
                    ? maintenanceModeAfterSuccess
                    : mustStayStopped || await MaintenanceModeAfterFailureAsync(kind, previousMaintenanceMode));
            await _audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    actor,
                    $"server.{kind}",
                    "server",
                    success,
                    message,
                    watch.ElapsedMilliseconds),
                CancellationToken.None);
        }

        return operation with
        {
            Phase = success ? ServerOperationPhase.Completed : ServerOperationPhase.Failed,
            FinishedAt = finishedAt,
            Success = success,
            Message = message
        };
    }

    // A failed operation normally leaves maintenance mode as it was. A failed stop is the exception when the game
    // is gone anyway: the admin asked for it to be down, so the watchdog must not start it again.
    private async Task<bool> MaintenanceModeAfterFailureAsync(ServerOperationKind kind, bool previousMaintenanceMode)
    {
        if (kind != ServerOperationKind.Stop || previousMaintenanceMode)
        {
            return previousMaintenanceMode;
        }

        try
        {
            var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, CancellationToken.None);
            return game.State == ManagedProcessState.Stopped;
        }
        catch (Exception)
        {
            // Without a trustworthy answer the pre-stop state stands.
            return previousMaintenanceMode;
        }
    }

    // The stored snapshots drive the state endpoint and the watchdog baseline, so they must reflect what the
    // operation actually did, whether it succeeded or failed half way.
    private async Task RefreshProcessSnapshotsAsync()
    {
        try
        {
            await ServerProcessProbe.RefreshAsync(_processes, _store, CancellationToken.None);
        }
        catch (Exception)
        {
            // Best effort: the next state read or watchdog tick probes again.
        }
    }
}
