using System.Diagnostics;
using Microsoft.Extensions.Logging;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Operations;

public sealed record PendingRestart(
    Guid Id,
    DateTimeOffset ExecuteAt,
    bool UpdateFirst,
    string? Reason,
    string Actor,
    string Source,
    IReadOnlyList<int> WarningsSent,
    string? LastWarningError);

public enum RestartCountdownStartOutcome
{
    Started,
    AlreadyPending,
    OperationActive,
    NotRunning,
    StateUnavailable,
    // WindrosePlus cannot show a message in game, so a "warned" restart would warn nobody. Error carries the reason.
    MessagingUnavailable,
    // The request named a server that is no longer the active one; nothing was scheduled.
    ActiveServerChanged
}

// FirstWarningSent is only meaningful when Outcome is Started. Error carries the reason for StateUnavailable and
// MessagingUnavailable.
public sealed record RestartCountdownStartResult(
    RestartCountdownStartOutcome Outcome,
    PendingRestart? Pending,
    bool FirstWarningSent,
    string? Error);

// A restart that happens after an in-game warning period instead of immediately, so players can finish what
// they are doing (a restart wipes the death-drop item caches). At most one countdown is pending; it lives in
// memory only, so restarting WRSM drops it.
public sealed class RestartCountdownService : BackgroundService
{
    public const string SourceManual = "manual";
    public const string SourceSchedule = "schedule";
    public const int MinMinutes = 1;
    public const int MaxMinutes = 60;
    public const string CancelledAnnouncement = "Scheduled restart cancelled.";
    public const string CancelledAction = "server.restartCountdown.cancelled";

    // Audit actor for a countdown that ends itself because the server it was announced for is gone.
    public const string AutomaticActor = "countdown";

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly WrsmConfig _config;
    private readonly ServerAnnouncer _announcer;
    private readonly ServerOperationsService _operations;
    private readonly IServerProcessManager _processes;
    private readonly ServerOperationStore _store;
    private readonly AuditLog _audit;
    private readonly ILogger<RestartCountdownService> _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    private PendingState? _pending;

    public RestartCountdownService(
        WrsmConfig config,
        ServerAnnouncer announcer,
        ServerOperationsService operations,
        IServerProcessManager processes,
        ServerOperationStore store,
        AuditLog audit,
        ILogger<RestartCountdownService> logger,
        TimeProvider? timeProvider = null)
    {
        _config = config;
        _announcer = announcer;
        _operations = operations;
        _processes = processes;
        _store = store;
        _audit = audit;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    public PendingRestart? Pending
    {
        get
        {
            lock (_gate)
            {
                return _pending?.ToSnapshot();
            }
        }
    }

    // Warning thresholds are whole minutes in 1..60, unique, largest first.
    public static int[] NormalizeWarningMinutes(IEnumerable<int>? warningMinutes)
    {
        return (warningMinutes ?? [])
            .Where(static minutes => minutes is >= MinMinutes and <= MaxMinutes)
            .Distinct()
            .OrderByDescending(static minutes => minutes)
            .ToArray();
    }

    // Schedules a restart in `minutes` and announces it immediately. Later warnings follow at every configured
    // WarningMinutes threshold below `minutes`. The caller decides what a failed first warning means: it is
    // reported through FirstWarningSent and recorded on the pending state.
    public async Task<RestartCountdownStartResult> StartAsync(
        int minutes,
        bool updateFirst,
        string actor,
        string? reason,
        string source,
        CancellationToken cancellationToken,
        string? expectedServerId = null)
    {
        if (minutes is < MinMinutes or > MaxMinutes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minutes),
                minutes,
                $"Countdown minutes must be between {MinMinutes} and {MaxMinutes}.");
        }

        if (source is not (SourceManual or SourceSchedule))
        {
            throw new ArgumentException($"Countdown source must be '{SourceManual}' or '{SourceSchedule}'.", nameof(source));
        }

        // expectedServerId is the server the admin confirmed the countdown for. It is checked up front, and again at
        // the point the countdown is committed below; the probes in between take time.
        if (expectedServerId is not null && !ActiveServerIdentity.Matches(_config, expectedServerId))
        {
            return Rejected(RestartCountdownStartOutcome.ActiveServerChanged);
        }

        if (Pending is not null)
        {
            return Rejected(RestartCountdownStartOutcome.AlreadyPending);
        }

        if (_store.GetState().ActiveOperation is not null)
        {
            return Rejected(RestartCountdownStartOutcome.OperationActive);
        }

        ManagedProcessSnapshot game;
        try
        {
            game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RestartCountdownStartResult(
                RestartCountdownStartOutcome.StateUnavailable,
                null,
                false,
                $"Could not determine whether the server is running: {ex.Message}");
        }

        if (game.State != ManagedProcessState.Running)
        {
            return Rejected(RestartCountdownStartOutcome.NotRunning);
        }

        // A countdown promises players a warning. Without an in-game message command it would restart an occupied
        // server unannounced, so it is refused before anything is scheduled.
        var messaging = await _announcer.GetAvailabilityAsync(cancellationToken);
        if (!messaging.Available)
        {
            return new RestartCountdownStartResult(
                RestartCountdownStartOutcome.MessagingUnavailable,
                null,
                false,
                messaging.Reason);
        }

        var trimmedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        PendingState state;
        lock (_gate)
        {
            // A countdown needs a running game and a server switch needs a stopped one, so once the probe above saw
            // the game running the selection cannot move under this check; the countdown also ends itself if the
            // running process it was scheduled for goes away.
            if (expectedServerId is not null && !ActiveServerIdentity.Matches(_config, expectedServerId))
            {
                return Rejected(RestartCountdownStartOutcome.ActiveServerChanged);
            }

            if (_pending is not null)
            {
                return Rejected(RestartCountdownStartOutcome.AlreadyPending);
            }

            state = new PendingState(
                Guid.NewGuid(),
                _time.GetUtcNow().AddMinutes(minutes),
                updateFirst,
                trimmedReason,
                actor,
                source,
                game.ProcessId,
                // Thresholds at or above the full duration are covered by the announcement made right now.
                NormalizeWarningMinutes(_config.Operations.ScheduledRestart.WarningMinutes)
                    .Where(threshold => threshold < minutes));
            _pending = state;
        }

        await WriteAuditAsync(
            actor,
            "server.restartCountdown.started",
            true,
            $"Restart in {minutes} {Plural(minutes)}{(updateFirst ? " with update" : "")} ({source}).",
            0,
            cancellationToken);

        var firstWarningSent = await AnnounceAsync(state, minutes, cancellationToken);
        return new RestartCountdownStartResult(
            RestartCountdownStartOutcome.Started,
            Pending ?? state.ToSnapshot(),
            firstWarningSent,
            null);
    }

    // Clears the pending countdown and tells the players, best effort. Returns false when none was pending.
    public async Task<bool> CancelAsync(string actor, CancellationToken cancellationToken, bool announce = true)
    {
        PendingState? state;
        lock (_gate)
        {
            state = _pending;
            _pending = null;
        }

        if (state is null)
        {
            return false;
        }

        await WriteAuditAsync(
            actor,
            CancelledAction,
            true,
            $"Restart countdown cancelled ({state.Source}).",
            0,
            cancellationToken);

        if (announce)
        {
            try
            {
                var result = await _announcer.SayAsync(CancelledAnnouncement, actor, cancellationToken);
                if (!result.Success)
                {
                    _logger.LogWarning("Restart countdown cancellation could not be announced: {Message}", result.Message);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Restart countdown cancellation could not be announced.");
            }
        }

        return true;
    }

    // One pass of the countdown loop: execute the restart when it is due, otherwise send the most urgent
    // warning whose threshold has been reached. Public so tests drive it with a manually advanced clock.
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        PendingState? state;
        var execute = false;
        var announceMinutes = 0;
        lock (_gate)
        {
            state = _pending;
            if (state is null)
            {
                return;
            }

            var now = _time.GetUtcNow();
            if (now >= state.ExecuteAt)
            {
                // Removing it here makes the execution single-shot and lets a late cancel report "nothing pending".
                _pending = null;
                execute = true;
            }
            else
            {
                // Thresholds are largest first, so the last one removed is the most urgent. A stalled loop must
                // not replay every missed warning at once.
                var remaining = state.ExecuteAt - now;
                while (state.Thresholds.Count > 0 && remaining <= TimeSpan.FromMinutes(state.Thresholds[0]))
                {
                    announceMinutes = state.Thresholds[0];
                    state.Thresholds.RemoveAt(0);
                }
            }
        }

        if (execute)
        {
            await ExecuteRestartAsync(state, cancellationToken);
        }
        else
        {
            // Every tick, not only when a warning is due: a countdown whose server is gone would otherwise stay
            // pending for minutes, blocking a new countdown and the day's scheduled restart. It also means a warning
            // is never sent for a server that is no longer there: the promise it makes is void, so the countdown ends
            // without another word.
            var staleReason = await FindSkipReasonAsync(state, cancellationToken, routine: true);
            if (staleReason is not null)
            {
                await CancelStaleAsync(state, staleReason, cancellationToken);
                return;
            }

            if (announceMinutes > 0)
            {
                await AnnounceAsync(state, announceMinutes, cancellationToken);
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TickInterval, _time);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    return;
                }

                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Restart countdown tick failed.");
            }
        }
    }

    private async Task ExecuteRestartAsync(PendingState state, CancellationToken cancellationToken)
    {
        var skipReason = await FindSkipReasonAsync(state, cancellationToken);
        if (skipReason is not null)
        {
            _logger.LogWarning("Restart countdown skipped: {Reason}", skipReason);
            await WriteAuditAsync(
                state.Actor,
                "server.restartCountdown.executed",
                false,
                $"Skipped: {skipReason}",
                0,
                cancellationToken);
            return;
        }

        var watch = Stopwatch.StartNew();
        var result = await _operations.RestartAsync(state.Actor, state.UpdateFirst, cancellationToken);
        watch.Stop();
        if (!result.Success)
        {
            _logger.LogWarning("Restart countdown restart failed: {Message}", result.Message);
        }

        await WriteAuditAsync(
            state.Actor,
            "server.restartCountdown.executed",
            result.Success,
            result.Message,
            watch.ElapsedMilliseconds,
            cancellationToken);
    }

    // Ends a countdown whose server is gone, silently: telling players about a restart that will not happen
    // would only confuse them. A countdown that was cancelled or replaced in the meantime is left alone.
    private async Task CancelStaleAsync(PendingState state, string reason, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_pending, state))
            {
                return;
            }

            _pending = null;
        }

        _logger.LogInformation("Restart countdown cancelled: {Reason}", reason);
        await WriteAuditAsync(
            AutomaticActor,
            CancelledAction,
            true,
            $"Restart countdown cancelled ({state.Source}): {reason}",
            0,
            cancellationToken);
    }

    // The players were told this server is about to restart. If it is no longer the same running process,
    // someone already stopped or restarted it, and restarting again would either start a server an admin
    // stopped on purpose or restart a fresh one.
    // routine marks the probe made on every tick: when it fails, the next tick tries again, so the failure is not
    // logged as a warning once a second.
    private async Task<string?> FindSkipReasonAsync(PendingState state, CancellationToken cancellationToken, bool routine = false)
    {
        ManagedProcessSnapshot game;
        try
        {
            game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The restart operation probes again and reports its own failure.
            _logger.Log(
                routine ? LogLevel.Debug : LogLevel.Warning,
                ex,
                "Could not probe the server during the restart countdown.");
            return null;
        }

        // An unknown state is no evidence that the server is gone; between ticks it may pass. The restart itself
        // does not run on a state it cannot confirm.
        if (routine && game.State == ManagedProcessState.Unknown)
        {
            return null;
        }

        if (game.State != ManagedProcessState.Running)
        {
            return "the server is no longer running.";
        }

        return state.GameProcessId is { } startedWith && game.ProcessId is { } current && startedWith != current
            ? "the server was restarted while the countdown was running."
            : null;
    }

    private async Task<bool> AnnounceAsync(PendingState state, int minutes, CancellationToken cancellationToken)
    {
        RconResult result;
        try
        {
            result = await _announcer.SayAsync(BuildWarning(minutes, state.Reason), state.Actor, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new RconResult(false, ex.Message);
        }

        lock (_gate)
        {
            // A countdown cancelled or executed while the message was in flight no longer tracks it.
            if (ReferenceEquals(_pending, state))
            {
                if (result.Success)
                {
                    state.WarningsSent.Add(minutes);
                }
                else
                {
                    state.LastWarningError = result.Message;
                }
            }
        }

        if (!result.Success)
        {
            _logger.LogWarning(
                "Restart countdown warning ({Minutes} {Unit}) was not delivered: {Message}",
                minutes,
                Plural(minutes),
                result.Message);
        }

        return result.Success;
    }

    private static string BuildWarning(int minutes, string? reason)
    {
        var message = $"Server restarting in {minutes} {Plural(minutes)}.";
        return string.IsNullOrWhiteSpace(reason) ? message : $"{message} {reason}";
    }

    private static string Plural(int minutes)
    {
        return minutes == 1 ? "minute" : "minutes";
    }

    private static RestartCountdownStartResult Rejected(RestartCountdownStartOutcome outcome)
    {
        return new RestartCountdownStartResult(outcome, null, false, null);
    }

    private Task WriteAuditAsync(
        string actor,
        string action,
        bool success,
        string message,
        long durationMs,
        CancellationToken cancellationToken)
    {
        return _audit.AppendAsync(
            new AuditEntry(_time.GetUtcNow(), actor, action, "server", success, message, durationMs),
            cancellationToken);
    }

    private sealed class PendingState
    {
        public PendingState(
            Guid id,
            DateTimeOffset executeAt,
            bool updateFirst,
            string? reason,
            string actor,
            string source,
            int? gameProcessId,
            IEnumerable<int> thresholds)
        {
            Id = id;
            ExecuteAt = executeAt;
            UpdateFirst = updateFirst;
            Reason = reason;
            Actor = actor;
            Source = source;
            GameProcessId = gameProcessId;
            Thresholds = thresholds.ToList();
        }

        public Guid Id { get; }

        public DateTimeOffset ExecuteAt { get; }

        public bool UpdateFirst { get; }

        public string? Reason { get; }

        public string Actor { get; }

        public string Source { get; }

        public int? GameProcessId { get; }

        // Thresholds still to announce, largest first.
        public List<int> Thresholds { get; }

        public List<int> WarningsSent { get; } = [];

        public string? LastWarningError { get; set; }

        public PendingRestart ToSnapshot()
        {
            return new PendingRestart(
                Id,
                ExecuteAt,
                UpdateFirst,
                Reason,
                Actor,
                Source,
                WarningsSent.ToArray(),
                LastWarningError);
        }
    }
}
