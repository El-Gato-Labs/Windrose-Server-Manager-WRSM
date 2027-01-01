namespace WRSM.Server.Operations;

public sealed class ServerOperationStore
{
    private const int MaxLogLines = 200;

    private readonly object sync = new();
    private readonly Queue<string> operationLog = new();
    private readonly Dictionary<ManagedProcessKind, List<DateTimeOffset>> watchdogRestarts = new();

    private bool watchdogEnabled = true;
    private string? watchdogSuspendedReason;
    private bool maintenanceMode;
    private long gameStartCount;
    private DateTimeOffset? notRespondingSince;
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

    // Begins the operation only when precondition holds. The precondition runs under the same lock that grants the
    // slot, and a server switch applies only while it holds the slot itself, so a precondition about the active
    // server cannot be invalidated between the check and the operation starting. Nothing is recorded when it fails.
    public OperationBeginResult TryBeginOperation(
        ServerOperationKind kind,
        string actor,
        Func<bool> precondition,
        out ServerOperationSnapshot? operation)
    {
        lock (sync)
        {
            if (activeOperation is not null)
            {
                operation = activeOperation;
                return OperationBeginResult.Busy;
            }

            if (!precondition())
            {
                operation = null;
                return OperationBeginResult.PreconditionFailed;
            }

            operation = BeginOperation(kind, actor);
            return OperationBeginResult.Started;
        }
    }

    public void SetPhase(Guid operationId,ServerOperationPhase phase, string message)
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

    // Declares that the game is going down on purpose, before it does. The flag is settled when the operation
    // completes; until then it keeps the watchdog from treating the exit as a crash, even if the request that
    // asked for the stop is gone.
    public void SetMaintenanceMode(bool enabled)
    {
        lock (sync)
        {
            maintenanceMode = enabled;
        }
    }

    // Enabling the watchdog is the admin's explicit "resume": it clears a crash-loop suspension and the
    // restart history so the next crash starts a fresh budget.
    public void SetWatchdogEnabled(bool enabled)
    {
        lock (sync)
        {
            watchdogEnabled = enabled;
            if (enabled)
            {
                ClearWatchdogSuspensionLocked();
            }
        }
    }

    public void ClearWatchdogSuspension()
    {
        lock (sync)
        {
            ClearWatchdogSuspensionLocked();
        }
    }

    public void SuspendWatchdog(string reason)
    {
        lock (sync)
        {
            watchdogSuspendedReason = reason;
            AppendLogLocked(reason);
        }
    }

    // Records a watchdog restart attempt for the process unless it would exceed maxRestarts within window.
    // Returns false (and records nothing) when the crash-loop limit is reached.
    public bool TryReserveWatchdogRestart(
        ManagedProcessKind kind,
        DateTimeOffset now,
        TimeSpan window,
        int maxRestarts)
    {
        lock (sync)
        {
            if (!watchdogRestarts.TryGetValue(kind, out var history))
            {
                history = new List<DateTimeOffset>();
                watchdogRestarts[kind] = history;
            }

            history.RemoveAll(timestamp => now - timestamp >= window);
            if (history.Count >= maxRestarts)
            {
                return false;
            }

            history.Add(now);
            return true;
        }
    }

    // Maintenance mode only means "WRSM stopped the game on purpose". When the game is observed running
    // with no WRSM operation in flight, an admin started it outside WRSM, so the flag no longer applies.
    public bool TryClearMaintenanceModeWhenIdle()
    {
        lock (sync)
        {
            if (!maintenanceMode || activeOperation is not null)
            {
                return false;
            }

            maintenanceMode = false;
            return true;
        }
    }

    // Counts the starts WRSM confirmed: the game process was alive after the start settled. The watchdog compares the
    // count between its checks, so a game that WRSM started and that died before the watchdog ever saw it running is
    // still a crash and not a server that was simply never up.
    public void RecordGameStarted()
    {
        lock (sync)
        {
            gameStartCount++;
        }
    }

    public long GetGameStartCount()
    {
        lock (sync)
        {
            return gameStartCount;
        }
    }

    public void SetNotRespondingSince(DateTimeOffset? since)
    {
        lock (sync)
        {
            notRespondingSince = since;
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
                watchdogEnabled ? watchdogSuspendedReason : null,
                maintenanceMode,
                activeOperation,
                operationLog.ToArray(),
                notRespondingSince);
        }
    }

    private WatchdogMode GetWatchdogModeLocked()
    {
        if (!watchdogEnabled)
        {
            return WatchdogMode.Disabled;
        }

        if (watchdogSuspendedReason is not null)
        {
            return WatchdogMode.Suspended;
        }

        return activeOperation is not null || maintenanceMode
            ? WatchdogMode.PausedByOperation
            : WatchdogMode.Enabled;
    }

    private void ClearWatchdogSuspensionLocked()
    {
        watchdogSuspendedReason = null;
        watchdogRestarts.Clear();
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

public enum OperationBeginResult
{
    Started,
    Busy,
    PreconditionFailed
}
