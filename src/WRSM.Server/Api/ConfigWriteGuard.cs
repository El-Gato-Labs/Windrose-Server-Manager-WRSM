using WRSM.Server.Backups;
using WRSM.Server.Operations;

namespace WRSM.Server.Api;

// Shared precondition for endpoints that edit files the game rewrites on shutdown (ServerDescription.json,
// WorldDescription.json) or holds open while running (mods): the game must be stopped and idle, no interrupted restore
// may be waiting to be finished, and the edit holds the server operation slot until it is done so nothing can start the
// game or begin another operation halfway through it.
public static class ConfigWriteGuard
{
    public const string OperationInProgressMessage = "A server operation is in progress.";

    public const string ProcessStateUnknownMessage = "Could not confirm the server is stopped; nothing was changed.";

    private const string ProbeFailedMessage = "Could not determine whether the server is running; nothing was changed.";

    // "Stop the server before changing world settings. The game rewrites its config on shutdown."
    public static string StopBeforeConfigChangeMessage(string thing)
    {
        return $"Stop the server before changing {thing}. The game rewrites its config on shutdown.";
    }

    // Checks the preconditions and, when they hold, takes the operation slot. The returned lease either carries the
    // response to send (Refusal) or owns the slot until it is disposed, so callers always wrap it in a using.
    public static async Task<ConfigWriteLease> AcquireAsync(
        IServerProcessManager processes,
        ServerOperationStore operations,
        RestoreRecoveryService recovery,
        string runningMessage,
        string actor,
        CancellationToken cancellationToken,
        Func<bool>? isExpectedServer = null)
    {
        // Refusals before the slot is taken leave no trace in the operation log.
        var refusal = CheckPreconditions(operations, recovery) ?? await CheckGameStoppedAsync(processes, runningMessage, cancellationToken);
        if (refusal is not null)
        {
            return ConfigWriteLease.Refused(refusal);
        }

        // Checked as the slot is taken: a server switch needs the slot too, so the server cannot change after this.
        var begin = operations.TryBeginOperation(ServerOperationKind.ConfigChange, actor, isExpectedServer ?? (() => true), out var operation);
        if (begin == OperationBeginResult.PreconditionFailed)
        {
            return ConfigWriteLease.Refused(ServerIdentityGuard.ChangedResponse());
        }

        if (begin != OperationBeginResult.Started || operation is null)
        {
            return ConfigWriteLease.Refused(Results.Conflict(new { error = OperationInProgressMessage }));
        }

        var lease = ConfigWriteLease.Held(operations, operation.Id);
        try
        {
            // The slot is held now, so nothing can start the game from here on. Check again to close the gap in which
            // an operation that was just finishing could have started it.
            refusal = await CheckGameStoppedAsync(processes, runningMessage, cancellationToken);
        }
        catch
        {
            lease.Dispose();
            throw;
        }

        if (refusal is not null)
        {
            lease.Dispose();
            return ConfigWriteLease.Refused(refusal);
        }

        return lease;
    }

    private static IResult? CheckPreconditions(ServerOperationStore operations, RestoreRecoveryService recovery)
    {
        if (operations.GetState().ActiveOperation is not null)
        {
            return Results.Conflict(new { error = OperationInProgressMessage });
        }

        var status = recovery.Inspect();
        return status.Blocked
            ? Results.Conflict(new { error = status.Notice ?? "An interrupted restore must be resolved first; nothing was changed." })
            : null;
    }

    private static async Task<IResult?> CheckGameStoppedAsync(
        IServerProcessManager processes,
        string runningMessage,
        CancellationToken cancellationToken)
    {
        ManagedProcessSnapshot game;
        try
        {
            game = await processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Results.Json(new { error = ProbeFailedMessage }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // Starting and Stopping count as running: the game is still reading or rewriting its config.
        return game.State switch
        {
            ManagedProcessState.Running or ManagedProcessState.Starting or ManagedProcessState.Stopping =>
                Results.Conflict(new { error = runningMessage }),
            ManagedProcessState.Unknown =>
                Results.Conflict(new { error = ProcessStateUnknownMessage }),
            _ => null
        };
    }
}

// Either a refusal to send back, or the operation slot of a config change that is about to be written. Disposing a
// held lease releases the slot with the maintenance mode the operation found.
public sealed class ConfigWriteLease : IDisposable
{
    private readonly ServerOperationStore? _operations;
    private readonly Guid _operationId;
    private readonly bool _maintenanceMode;
    private bool _disposed;
    private bool _success = true;
    private string _message = "Config change finished.";

    private ConfigWriteLease(IResult? refusal, ServerOperationStore? operations, Guid operationId)
    {
        Refusal = refusal;
        _operations = operations;
        _operationId = operationId;
        _maintenanceMode = operations?.GetState().MaintenanceMode ?? false;
    }

    // Holds nothing and refuses nothing: for a request that turns out not to touch any game file.
    public static ConfigWriteLease None { get; } = new(null, null, Guid.Empty);

    // The response to return instead of making the change; null when the lease holds the operation slot.
    public IResult? Refusal { get; }

    internal static ConfigWriteLease Refused(IResult refusal)
    {
        return new ConfigWriteLease(refusal, null, Guid.Empty);
    }

    internal static ConfigWriteLease Held(ServerOperationStore operations, Guid operationId)
    {
        return new ConfigWriteLease(null, operations, operationId);
    }

    // Records in the operation log that the change did not go through.
    public void Fail(string message)
    {
        _success = false;
        _message = message;
    }

    public void Dispose()
    {
        if (_disposed || _operations is null)
        {
            return;
        }

        _disposed = true;
        _operations.CompleteOperation(_operationId, _success, _message, _maintenanceMode);
    }
}
