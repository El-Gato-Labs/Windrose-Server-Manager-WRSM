using Microsoft.Extensions.Logging;
using WRSM.Server.Config;

namespace WRSM.Server.Operations;

public sealed class WrsmWatchdogService : BackgroundService
{
    private readonly IServerProcessManager _processes;
    private readonly ServerOperationStore _store;
    private readonly WrsmConfig _config;
    private readonly ILogger<WrsmWatchdogService> _logger;

    public WrsmWatchdogService(
        IServerProcessManager processes,
        ServerOperationStore store,
        WrsmConfig config,
        ILogger<WrsmWatchdogService> logger)
    {
        _processes = processes;
        _store = store;
        _config = config;
        _logger = logger;
        CheckInterval = TimeSpan.FromSeconds(Math.Max(1, config.Operations.Watchdog.IntervalSeconds));
    }

    public TimeSpan CheckInterval { get; }

    public async Task CheckOnceAsync(CancellationToken cancellationToken)
    {
        var state = _store.GetState();
        if (state.WatchdogMode != WatchdogMode.Enabled)
        {
            return;
        }

        var dashboard = await _processes.GetProcessAsync(
            ManagedProcessKind.WindrosePlusDashboard,
            cancellationToken);
        _store.SetProcess(dashboard);
        if (dashboard.State == ManagedProcessState.Stopped)
        {
            if (string.IsNullOrWhiteSpace(_config.Operations.WindrosePlusLauncher))
            {
                _store.AppendLog("WindrosePlus dashboard launcher is not configured; Auto Restart skipped dashboard start.");
            }
            else
            {
                await _processes.StartAsync(
                    ManagedProcessKind.WindrosePlusDashboard,
                    _store.AppendLog,
                    cancellationToken);
            }
        }

        var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        _store.SetProcess(game);
        if (game.State == ManagedProcessState.Stopped)
        {
            await _processes.StartAsync(ManagedProcessKind.Game, _store.AppendLog, cancellationToken);
        }
    }

    public async Task CheckOnceSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await CheckOnceAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WRSM Auto Restart check failed.");
            _store.AppendLog($"Auto Restart check failed: {ex.Message}");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await CheckOnceSafelyAsync(stoppingToken);
        }
    }
}
