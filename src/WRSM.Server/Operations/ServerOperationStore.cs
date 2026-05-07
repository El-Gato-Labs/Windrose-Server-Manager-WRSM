namespace WRSM.Server.Operations;

public sealed class ServerOperationStore
{
    private const int MaxLogLines = 200;

    private readonly object sync = new();
    private readonly Queue<string> operationLog = new();

    private bool watchdogEnabled = true;
    private bool maintenanceMode;
    private ServerOperationSnapshot? activeOperation;
    private ManagedProcessSnapshot game = new(ManagedProcessKind.Game, ManagedProcessState.Unknown, null, null);
    private ManagedProcessSnapshot windrosePlusDashboard = new(ManagedProcessKind.WindrosePlusDashboard, ManagedProcessState.Unknown, null, null);

    public ServerOperationSnapshot BeginOperation(ServerOperationKind kind, string actor)
    {
        lock (sync)
        {
            if (activeOperation is not null)
            {
                throw new InvalidOperationException("Another server operation is already active.");
            }

            activeOperation = new ServerOperationSnapshot(
                Guid.NewGuid(),
                kind,
                ServerOperationPhase.Queued,
                actor,
                DateTimeOffset.UtcNow,
                null,
                false,
                "Queued");
            AppendLogLocked($"{kind}: queued by {actor}");
            return activeOperation;
        }
    }

    public bool TryBeginOperation(ServerOperationKind kind, string actor, out ServerOperationSnapshot operation)
    {
        lock (sync)
        {
            if (activeOperation is not null)
            {
                operation = activeOperation;
                return false;
            }

            operation = BeginOperation(kind, actor);
            return true;
        }
    }

    public void SetPhase(Guid operationId, ServerOperationPhase phase, string message)
    {
        lock (sync)
        {
            if (activeOperation?.Id != operationId)
            {
                return;
            }

            activeOperation = activeOperation with
            {
                Phase = phase,
                Message = message
            };
            AppendLogLocked(message);
        }
    }

    public void CompleteOperation(Guid operationId, bool success, string message, bool maintenanceMode)
    {
        lock (sync)
        {
            if (activeOperation?.Id != operationId)
            {
                return;
            }

            activeOperation = activeOperation with
            {
                Phase = success ? ServerOperationPhase.Completed : ServerOperationPhase.Failed,
                FinishedAt = DateTimeOffset.UtcNow,
                Success = success,
                Message = message
            };
            AppendLogLocked(message);
            this.maintenanceMode = maintenanceMode;
            activeOperation = null;
        }
    }

    public void SetWatchdogEnabled(bool enabled)
    {
        lock (sync)
        {
            watchdogEnabled = enabled;
        }
    }

    public void SetProcess(ManagedProcessSnapshot snapshot)
    {
        lock (sync)
        {
            switch (snapshot.Kind)
            {
                case ManagedProcessKind.Game:
                    game = snapshot;
                    break;
                case ManagedProcessKind.WindrosePlusDashboard:
                    windrosePlusDashboard = snapshot;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(snapshot));
            }
        }
    }

    public void AppendLog(string message)
    {
        lock (sync)
        {
            AppendLogLocked(message);
        }
    }

    public ServerStateSnapshot GetState()
    {
        lock (sync)
        {
            var watchdogMode = GetWatchdogModeLocked();
            return new ServerStateSnapshot(
                game,
                windrosePlusDashboard,
                watchdogMode,
                watchdogEnabled,
                maintenanceMode,
                activeOperation,
                operationLog.ToArray());
        }
    }

    private WatchdogMode GetWatchdogModeLocked()
    {
        if (!watchdogEnabled)
        {
            return WatchdogMode.Disabled;
        }

        return activeOperation is not null || maintenanceMode
            ? WatchdogMode.PausedByOperation
            : WatchdogMode.Enabled;
    }

    private void AppendLogLocked(string message)
    {
        operationLog.Enqueue(message);
        while (operationLog.Count > MaxLogLines)
        {
            operationLog.Dequeue();
        }
    }
}
