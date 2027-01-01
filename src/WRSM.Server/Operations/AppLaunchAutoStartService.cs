using Microsoft.Extensions.Logging;
using WRSM.Server.Config;

namespace WRSM.Server.Operations;

// Starts the selected server once after WRSM launches when auto-start is enabled for it (or globally).
// The Auto Restart watchdog never does this; it only recovers from crashes.
public sealed class AppLaunchAutoStartService : BackgroundService
{
    private const string AutoStartActor = "autostart";
    private static readonly TimeSpan DefaultStartupDelay = TimeSpan.FromSeconds(5);

    private readonly WrsmConfig _config;
    private readonly IServerProcessManager _processes;
    private readonly ServerOperationsService _operations;
    private readonly ServerOperationStore _store;
    private readonly ILogger<AppLaunchAutoStartService> _logger;
    private readonly TimeSpan _startupDelay;

    public AppLaunchAutoStartService(
        WrsmConfig config,
        IServerProcessManager processes,
        ServerOperationsService operations,
        ServerOperationStore store,
        ILogger<AppLaunchAutoStartService> logger,
        TimeSpan? startupDelay = null)
    {
        _config = config;
        _processes = processes;
        _operations = operations;
        _store = store;
        _logger = logger;
        _startupDelay = startupDelay ?? DefaultStartupDelay;
    }

    // Returns true when a start was attempted. Never throws, so a failure cannot take WRSM down.
    public async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!IsAutoStartRequested())
            {
                return false;
            }

            var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
            if (game.State == ManagedProcessState.Running)
            {
                _store.AppendLog($"Auto-start skipped: the game server is already running (PID {game.ProcessId}).");
                return false;
            }

            var foreign = await _processes.FindForeignGameProcessesAsync(cancellationToken);
            if (foreign.Count > 0)
            {
                _store.AppendLog(
                    $"Auto-start skipped: another Windrose server is already running (PID {foreign[0].ProcessId}). " +
                    "Windrose allows one dedicated server per PC.");
                return false;
            }

            _store.AppendLog("Auto-start: starting the game server.");
            var result = await _operations.StartAsync(AutoStartActor, cancellationToken);
            if (!result.Success)
            {
                _logger.LogWarning("WRSM auto-start could not start the game server: {Message}", result.Message);
                _store.AppendLog($"Auto-start failed: {result.Message}");
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WRSM auto-start failed.");
            _store.AppendLog($"Auto-start failed: {ex.Message}");
            return false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(_startupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await RunOnceAsync(stoppingToken);
    }

    private bool IsAutoStartRequested()
    {
        if (_config.AutoStartServerOnAppLaunch)
        {
            return true;
        }

        var servers = _config.Servers;
        var active = servers.FirstOrDefault(server => string.Equals(server.Id, _config.ActiveServerId, StringComparison.Ordinal))
            ?? servers.FirstOrDefault();
        return active?.AutoStartOnAppLaunch == true;
    }
}
