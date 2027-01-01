namespace WRSM.Server.Operations;

public interface IServerProcessManager
{
    Task<ManagedProcessSnapshot> GetProcessAsync(ManagedProcessKind kind, CancellationToken cancellationToken = default);
    Task StartAsync(ManagedProcessKind kind, Action<string> log, CancellationToken cancellationToken = default);
    Task StopAsync(ManagedProcessKind kind, Action<string> log, CancellationToken cancellationToken = default);
    Task RunSteamUpdateAsync(bool validate, Action<string> log, CancellationToken cancellationToken = default);

    // Game processes that match the configured process names but run from outside the active install directory.
    Task<IReadOnlyList<ForeignProcessInfo>> FindForeignGameProcessesAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<ForeignProcessInfo>>([]);
    }
}

public sealed record ForeignProcessInfo(int ProcessId, string? ExecutablePath);

// Windrose allows one dedicated server per PC, so starting is refused while any server process is alive.
// The process manager and the operations service share these messages so both layers fail identically.
internal static class StartGuardMessages
{
    public static string AlreadyRunning(int? processId)
    {
        return $"Game server is already running (PID {FormatProcessId(processId)}).";
    }

    public static string ForeignServerRunning(ForeignProcessInfo foreign)
    {
        var location = string.IsNullOrWhiteSpace(foreign.ExecutablePath)
            ? "an unreadable location"
            : foreign.ExecutablePath;
        return $"Another Windrose server is already running from {location} (PID {foreign.ProcessId}). " +
            "Windrose allows one dedicated server per PC; stop it before starting this server.";
    }

    private static string FormatProcessId(int? processId)
    {
        return processId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
    }
}

internal static class ServerProcessProbe
{
    // Refreshes both stored process snapshots from live process state. A probe that throws keeps the
    // previous snapshot for that process so one failing probe cannot hide the other one.
    public static async Task RefreshAsync(
        IServerProcessManager processes,
        ServerOperationStore store,
        CancellationToken cancellationToken)
    {
        foreach (var kind in new[] { ManagedProcessKind.Game, ManagedProcessKind.WindrosePlusDashboard })
        {
            try
            {
                store.SetProcess(await processes.GetProcessAsync(kind, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Keep the previous snapshot; the next successful probe replaces it.
            }
        }
    }
}
