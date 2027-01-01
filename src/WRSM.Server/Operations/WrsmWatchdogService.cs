using Microsoft.Extensions.Logging;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Operations;

// Auto Restart recovers from crashes only. It never starts a server that was already stopped when WRSM
// launched or that an admin stopped on purpose; the auto-start setting owns launch-time starts.
public sealed class WrsmWatchdogService : BackgroundService
{
    private const string WatchdogActor = "watchdog";

    // How long a running game may go without any WindrosePlus or WRSM plugin signal, after producing one, before it is
    // reported as not responding.
    internal static readonly TimeSpan NotRespondingAfter = TimeSpan.FromMinutes(5);

    private readonly IServerProcessManager _processes;
    private readonly ServerOperationStore _store;
    private readonly WrsmConfig _config;
    private readonly ServerOperationsService _operations;
    private readonly AuditLog _audit;
    private readonly ILogger<WrsmWatchdogService> _logger;
    private readonly TimeProvider _time;
    private readonly IWindrosePlusDataFiles? _dataFiles;

    private ManagedProcessState? _previousGameState;
    private long _seenGameStartCount;

    // Responsiveness of the current game process: which process it is, and when one of its in-game signals was last
    // seen fresh. Null until a signal was seen for that process, so a server that never produced one (WindrosePlus not
    // installed, or still booting) is never reported as not responding.
    private int? _responsivenessProcessId;
    private DateTimeOffset? _lastSignalAt;
    private ManagedProcessState? _previousDashboardState;
    private bool _gameRestartPending;
    private bool _dashboardRestartPending;
    private string? _lastGameRestartFailure;

    public WrsmWatchdogService(
        IServerProcessManager processes,
        ServerOperationStore store,
        WrsmConfig config,
        ServerOperationsService operations,
        AuditLog audit,
        ILogger<WrsmWatchdogService> logger,
        TimeProvider? timeProvider = null,
        IWindrosePlusDataFiles? dataFiles = null)
    {
        _processes = processes;
        _store = store;
        _config = config;
        _operations = operations;
        _audit = audit;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _dataFiles = dataFiles;
        _seenGameStartCount = store.GetGameStartCount();
    }

    // Read on every loop, so a changed interval applies from the next check.
    public TimeSpan CheckInterval => TimeSpan.FromSeconds(Math.Max(1, _config.Operations.Watchdog.IntervalSeconds));

    public async Task CheckOnceAsync(CancellationToken cancellationToken)
    {
        // Probe first and always, so the stored process state stays fresh whatever the watchdog mode is.
        var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        _store.SetProcess(game);
        var dashboard = await _processes.GetProcessAsync(ManagedProcessKind.WindrosePlusDashboard, cancellationToken);
        _store.SetProcess(dashboard);

        await CheckResponsivenessAsync(game);

        // The first observation after WRSM launches has no previous state, so it is only a baseline.
        var previousGame = _previousGameState;
        var previousDashboard = _previousDashboardState;
        // Unknown says nothing about whether the game is up (a server process whose location cannot be read is
        // running, but may not be this one), so it never becomes the baseline: the watchdog neither acts on it
        // nor forgets that the game was running before it.
        if (game.State != ManagedProcessState.Unknown)
        {
            _previousGameState = game.State;
        }

        _previousDashboardState = dashboard.State;

        if (game.State == ManagedProcessState.Running && _store.TryClearMaintenanceModeWhenIdle())
        {
            _store.AppendLog("Game server was found running outside WRSM; maintenance mode cleared.");
        }

        // A start WRSM confirmed since the last check means the game was up, even when no check saw it running: it can
        // die between the start and the next check.
        var startCount = _store.GetGameStartCount();
        var startedSinceLastCheck = startCount != _seenGameStartCount;

        var state = _store.GetState();
        if (state.WatchdogMode != WatchdogMode.Enabled)
        {
            // An admin stopping the server, disabling Auto Restart, or a crash-loop suspension all cancel a
            // pending restart. A running operation only pauses it.
            if (state.MaintenanceMode || state.WatchdogMode != WatchdogMode.PausedByOperation)
            {
                _gameRestartPending = false;
                _dashboardRestartPending = false;
                _seenGameStartCount = startCount;
            }

            return;
        }

        _seenGameStartCount = startCount;
        if ((previousGame == ManagedProcessState.Running || startedSinceLastCheck) &&
            game.State == ManagedProcessState.Stopped)
        {
            _gameRestartPending = true;
            _store.AppendLog("Game server stopped unexpectedly.");
        }

        if (previousDashboard == ManagedProcessState.Running && dashboard.State == ManagedProcessState.Stopped)
        {
            _dashboardRestartPending = true;
            _store.AppendLog("WindrosePlus dashboard stopped unexpectedly.");
        }

        _gameRestartPending &= game.State == ManagedProcessState.Stopped;
        _dashboardRestartPending &= dashboard.State == ManagedProcessState.Stopped;

        if (_dashboardRestartPending)
        {
            await RestartDashboardAsync(cancellationToken);
        }

        if (_gameRestartPending && _store.GetState().WatchdogMode == WatchdogMode.Enabled)
        {
            await RestartGameAsync(cancellationToken);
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
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(CheckInterval, _time, stoppingToken);
            await CheckOnceSafelyAsync(stoppingToken);
        }
    }

    // Detection only: a frozen server is reported, never restarted, because a server that is only slow (a long save, a
    // stalled disk) would lose progress to a kill. The report clears when a signal is fresh again, when the game
    // process changes, and when it stops.
    private async Task CheckResponsivenessAsync(ManagedProcessSnapshot game)
    {
        if (_dataFiles is null || game.State == ManagedProcessState.Unknown)
        {
            return;
        }

        if (game.State != ManagedProcessState.Running || game.ProcessId != _responsivenessProcessId)
        {
            _responsivenessProcessId = game.State == ManagedProcessState.Running ? game.ProcessId : null;
            _lastSignalAt = null;
            _store.SetNotRespondingSince(null);
            if (game.State != ManagedProcessState.Running)
            {
                return;
            }
        }

        var now = _time.GetUtcNow();
        bool fresh;
        try
        {
            fresh = _dataFiles.ReadHealth() is { IsStale: false } || _dataFiles.ReadPluginFeed().IsFresh;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Unreadable signals say nothing either way.
            return;
        }

        var state = _store.GetState();
        if (fresh)
        {
            _lastSignalAt = now;
            if (state.NotRespondingSince is not null)
            {
                _store.SetNotRespondingSince(null);
                _store.AppendLog("Game server is responding again.");
            }

            return;
        }

        // An operation may be stopping or restarting the game on purpose; a graceful stop can take minutes.
        if (_lastSignalAt is not { } lastSignal ||
            state.NotRespondingSince is not null ||
            state.ActiveOperation is not null ||
            now - lastSignal < NotRespondingAfter)
        {
            return;
        }

        _store.SetNotRespondingSince(lastSignal);
        var minutes = (int)Math.Floor((now - lastSignal).TotalMinutes);
        var processId = game.ProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        var message = $"Game server is not responding: its process (PID {processId}) is running but WindrosePlus and the " +
            $"WRSM plugin have reported nothing for {minutes} minutes. It is not restarted automatically.";
        _store.AppendLog(message);
        _logger.LogWarning("{Message}", message);
        await _audit.AppendAsync(
            new AuditEntry(now, WatchdogActor, "watchdog.notResponding", "server", true, message, 0),
            CancellationToken.None);
    }

    // The restart goes through the operations service so it respects the operation lock, the start guards
    // and the audit log like any admin-initiated start.
    private async Task RestartGameAsync(CancellationToken cancellationToken)
    {
        if (!await TryReserveRestartAsync(ManagedProcessKind.Game, "server", "Game server", cancellationToken))
        {
            _gameRestartPending = false;
            return;
        }

        _store.AppendLog("Auto Restart: restarting the game server.");
        var result = await _operations.StartAsync(WatchdogActor, cancellationToken);
        _lastGameRestartFailure = result.Success ? null : result.Message;
        if (!result.Success)
        {
            _logger.LogWarning("WRSM Auto Restart could not start the game server: {Message}", result.Message);
        }
    }

    private async Task RestartDashboardAsync(CancellationToken cancellationToken)
    {
        WrsmConfigStore.RefreshActiveWindrosePlusLauncher(_config);
        if (string.IsNullOrWhiteSpace(_config.Operations.WindrosePlusLauncher))
        {
            _dashboardRestartPending = false;
            _store.AppendLog("WindrosePlus dashboard launcher is not configured; Auto Restart skipped dashboard start.");
            return;
        }

        if (!await TryReserveRestartAsync(ManagedProcessKind.WindrosePlusDashboard, "windroseplus", "WindrosePlus dashboard", cancellationToken))
        {
            _dashboardRestartPending = false;
            return;
        }

        var success = false;
        var message = "restarted after unexpected exit";
        try
        {
            await _processes.StartAsync(ManagedProcessKind.WindrosePlusDashboard, _store.AppendLog, cancellationToken);
            success = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            message = ex.Message;
            _store.AppendLog($"Auto Restart could not start the WindrosePlus dashboard: {ex.Message}");
            _logger.LogWarning(ex, "WRSM Auto Restart could not start the WindrosePlus dashboard.");
        }

        await _audit.AppendAsync(
            new AuditEntry(_time.GetUtcNow(), WatchdogActor, "watchdog.restart", "windroseplus", success, message, 0),
            CancellationToken.None);
    }

    // Applies the crash-loop limit: more than MaxRestarts restarts of one process within the window suspends
    // Auto Restart until an admin re-enables it, instead of restarting a crashing server forever.
    private async Task<bool> TryReserveRestartAsync(
        ManagedProcessKind kind,
        string auditTarget,
        string displayName,
        CancellationToken cancellationToken)
    {
        var watchdog = _config.Operations.Watchdog;
        var maxRestarts = Math.Max(1, watchdog.MaxRestarts);
        var windowMinutes = Math.Max(1, watchdog.RestartWindowMinutes);
        var now = _time.GetUtcNow();
        if (_store.TryReserveWatchdogRestart(kind, now, TimeSpan.FromMinutes(windowMinutes), maxRestarts))
        {
            return true;
        }

        var reason = $"{displayName} stopped unexpectedly more than {maxRestarts} times within {windowMinutes} minutes; " +
            "Auto Restart is suspended until it is re-enabled.";
        if (kind == ManagedProcessKind.Game && !string.IsNullOrWhiteSpace(_lastGameRestartFailure))
        {
            reason += $" Last restart attempt failed: {_lastGameRestartFailure}";
        }

        _store.SuspendWatchdog(reason);
        _logger.LogError("WRSM Auto Restart suspended. {Reason}", reason);
        await _audit.AppendAsync(
            new AuditEntry(now, WatchdogActor, "watchdog.suspended", auditTarget, true, reason, 0),
            CancellationToken.None);
        return false;
    }
}
