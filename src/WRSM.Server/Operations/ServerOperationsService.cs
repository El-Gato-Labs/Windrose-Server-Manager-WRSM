using System.Diagnostics;
using WRSM.Server.Audit;
using WRSM.Server.Config;

namespace WRSM.Server.Operations;

public sealed class ServerOperationsService
{
    private readonly IServerProcessManager _processes;
    private readonly ServerOperationStore _store;
    private readonly AuditLog _audit;
    private readonly WrsmConfig? _config;
    private readonly ISteamCmdInstaller? _steamCmdInstaller;

    public ServerOperationsService(
        IServerProcessManager processes,
        ServerOperationStore store,
        AuditLog audit,
        WrsmConfig? config = null,
        ISteamCmdInstaller? steamCmdInstaller = null)
    {
        _processes = processes;
        _store = store;
        _audit = audit;
        _config = config;
        _steamCmdInstaller = steamCmdInstaller;
    }

    public Task<ServerOperationSnapshot> StartAsync(string actor, CancellationToken cancellationToken)
    {
        return RunAsync(
            ServerOperationKind.Start,
            actor,
            maintenanceModeAfterSuccess: false,
            async (operation, ct) =>
            {
                _store.SetPhase(operation.Id, ServerOperationPhase.StartingWindrosePlus, "Starting WindrosePlus dashboard.");
                await StartWindrosePlusDashboardIfConfiguredAsync(ct);

                _store.SetPhase(operation.Id, ServerOperationPhase.StartingGame, "Starting game server.");
                await _processes.StartAsync(ManagedProcessKind.Game, _store.AppendLog, ct);
            },
            cancellationToken);
    }

    public Task<ServerOperationSnapshot> StopAsync(string actor, CancellationToken cancellationToken)
    {
        return RunAsync(
            ServerOperationKind.Stop,
            actor,
            maintenanceModeAfterSuccess: true,
            async (operation, ct) =>
            {
                _store.SetPhase(operation.Id, ServerOperationPhase.Stopping, "Stopping game server.");
                await _processes.StopAsync(ManagedProcessKind.Game, _store.AppendLog, ct);
            },
            cancellationToken);
    }

    public Task<ServerOperationSnapshot> RestartAsync(string actor, bool updateFirst, CancellationToken cancellationToken)
    {
        return RunAsync(
            updateFirst ? ServerOperationKind.RestartWithUpdate : ServerOperationKind.Restart,
            actor,
            maintenanceModeAfterSuccess: false,
            async (operation, ct) =>
            {
                _store.SetPhase(operation.Id, ServerOperationPhase.Stopping, "Stopping game server.");
                await _processes.StopAsync(ManagedProcessKind.Game, _store.AppendLog, ct);

                if (updateFirst)
                {
                    _store.SetPhase(operation.Id, ServerOperationPhase.Updating, "Updating game server.");
                    await EnsureSteamCmdInstalledAsync(ct);
                    await _processes.RunSteamUpdateAsync(validate: true, _store.AppendLog, ct);
                }

                _store.SetPhase(operation.Id, ServerOperationPhase.StartingWindrosePlus, "Starting WindrosePlus dashboard.");
                await StartWindrosePlusDashboardIfConfiguredAsync(ct);

                _store.SetPhase(operation.Id, ServerOperationPhase.StartingGame, "Starting game server.");
                await _processes.StartAsync(ManagedProcessKind.Game, _store.AppendLog, ct);
            },
            cancellationToken);
    }

    public Task<ServerOperationSnapshot> UpdateWhileStoppedAsync(string actor, bool startAfterUpdate, CancellationToken cancellationToken)
    {
        return RunAsync(
            ServerOperationKind.UpdateWhileStopped,
            actor,
            maintenanceModeAfterSuccess: !startAfterUpdate,
            async (operation, ct) =>
            {
                _store.SetPhase(operation.Id, ServerOperationPhase.Updating, "Updating game server.");
                await EnsureSteamCmdInstalledAsync(ct);
                await _processes.RunSteamUpdateAsync(validate: true, _store.AppendLog, ct);

                if (startAfterUpdate)
                {
                    _store.SetPhase(operation.Id, ServerOperationPhase.StartingWindrosePlus, "Starting WindrosePlus dashboard.");
                    await StartWindrosePlusDashboardIfConfiguredAsync(ct);

                    _store.SetPhase(operation.Id, ServerOperationPhase.StartingGame, "Starting game server.");
                    await _processes.StartAsync(ManagedProcessKind.Game, _store.AppendLog, ct);
                }
            },
            cancellationToken);
    }

    private async Task EnsureSteamCmdInstalledAsync(CancellationToken cancellationToken)
    {
        if (_steamCmdInstaller is null)
        {
            return;
        }

        await _steamCmdInstaller.EnsureInstalledAsync(_store.AppendLog, cancellationToken);
    }

    private Task StartWindrosePlusDashboardIfConfiguredAsync(CancellationToken cancellationToken)
    {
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
        CancellationToken cancellationToken)
    {
        var previousMaintenanceMode = _store.GetState().MaintenanceMode;
        var watch = Stopwatch.StartNew();
        if (!_store.TryBeginOperation(kind, actor, out var operation))
        {
            watch.Stop();
            var now = DateTimeOffset.UtcNow;
            var conflictMessage = "Another server operation is already active.";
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

        var success = false;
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
        }
        finally
        {
            watch.Stop();
            finishedAt = DateTimeOffset.UtcNow;
            _store.CompleteOperation(
                operation.Id,
                success,
                message,
                success ? maintenanceModeAfterSuccess : previousMaintenanceMode);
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
}
