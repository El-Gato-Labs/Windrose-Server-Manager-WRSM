namespace WRSM.Server.Operations;

public sealed class UnavailableServerProcessManager : IServerProcessManager
{
    private const string Message = "Server process manager is not configured.";

    public Task<ManagedProcessSnapshot> GetProcessAsync(
        ManagedProcessKind kind,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new ManagedProcessSnapshot(kind, ManagedProcessState.Unknown, null, Message));
    }

    public Task StartAsync(
        ManagedProcessKind kind,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException(Message);
    }

    public Task StopAsync(
        ManagedProcessKind kind,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException(Message);
    }

    public Task RunSteamUpdateAsync(
        bool validate,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException(Message);
    }
}
