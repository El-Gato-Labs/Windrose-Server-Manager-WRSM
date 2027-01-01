namespace WRSM.Server.Operations;

public enum ManagedProcessKind
{
    Game,
    WindrosePlusDashboard
}

public enum ManagedProcessState
{
    Unknown,
    Running,
    Stopped,
    Starting,
    Stopping,
    Failed
}

public enum WatchdogMode
{
    Enabled,
    Disabled,
    PausedByOperation,
    Suspended
}

public enum ServerOperationKind
{
    None,
    Start,
    Stop,
    Restart,
    RestartWithUpdate,
    UpdateWhileStopped,
    Restore,
    ConfigChange
}

public enum ServerOperationPhase
{
    Idle,
    Queued,
    Starting,
    Stopping,
    Updating,
    StartingWindrosePlus,
    StartingGame,
    Completed,
    Failed,
    Restoring
}

public sealed record ManagedProcessSnapshot(
    ManagedProcessKind Kind,
    ManagedProcessState State,
    int? ProcessId,
    string? Detail);

public sealed record ServerOperationSnapshot(
    Guid Id,
    ServerOperationKind Kind,
    ServerOperationPhase Phase,
    string Actor,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    bool Success,
    string Message);

public sealed record ServerStateSnapshot(
    ManagedProcessSnapshot Game,
    ManagedProcessSnapshot WindrosePlusDashboard,
    WatchdogMode WatchdogMode,
    bool WatchdogEnabled,
    string? WatchdogSuspendedReason,
    bool MaintenanceMode,
    ServerOperationSnapshot? ActiveOperation,
    IReadOnlyList<string> OperationLog,
    // Set while the game process runs but has stopped producing the WindrosePlus and WRSM plugin signals it produced
    // earlier in this run: when it was last seen responding. Detection only; nothing restarts a frozen server.
    DateTimeOffset? NotRespondingSince = null);

public sealed record Capability(
    string Name,
    bool Available,
    string Source,
    string Reason);
