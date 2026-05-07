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
    PausedByOperation
}

public enum ServerOperationKind
{
    None,
    Start,
    Stop,
    Restart,
    RestartWithUpdate,
    UpdateWhileStopped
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
    Failed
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
    bool MaintenanceMode,
    ServerOperationSnapshot? ActiveOperation,
    IReadOnlyList<string> OperationLog);

public sealed record Capability(
    string Name,
    bool Available,
    string Source,
    string Reason);
