namespace WRSM.Server.Operations;

public interface IServerProcessManager
{
    Task<ManagedProcessSnapshot> GetProcessAsync(ManagedProcessKind kind, CancellationToken cancellationToken = default);
    Task StartAsync(ManagedProcessKind kind, Action<string> log, CancellationToken cancellationToken = default);
    Task StopAsync(ManagedProcessKind kind, Action<string> log, CancellationToken cancellationToken = default);
    Task RunSteamUpdateAsync(bool validate, Action<string> log, CancellationToken cancellationToken = default);
}
