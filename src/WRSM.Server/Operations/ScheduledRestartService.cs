using Microsoft.Extensions.Logging;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Operations;

// Restarts the server once per local day at the configured time, without wiping players' death-drop item
// caches: what happens when players are online is the WhenPlayersOnline policy (postpone, warn in game and
// count down, or force).
public sealed class ScheduledRestartService : BackgroundService
{
    public const string SkippedAction = "server.scheduledRestart.skipped";
    public const string PostponedAction = "server.scheduledRestart.postponed";
    public const string StartedAction = "server.scheduledRestart.started";

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    // How long after the scheduled time a check may still start the restart. A check that is late (a stalled
    // loop, a sleeping host) still runs the day's restart; past this bound the restart would land in the
    // middle of the day, so it is skipped and audited instead.
    private static readonly TimeSpan CatchUpWindow = TimeSpan.FromMinutes(30);

    private readonly WrsmConfig _config;
    private readonly ServerOperationsService _operations;
    private readonly IServerProcessManager _processes;
    private readonly IPlayerPresence _presence;
    private readonly RestartCountdownService _countdown;
    private readonly AuditLog _audit;
    private readonly ILogger<ScheduledRestartService> _logger;
    private readonly DateTimeOffset _startedAt;

    // The instant of the last slot that was handled (run, skipped, or passed over after a schedule change).
    private DateTimeOffset? _lastHandledSlot;

    // A slot that came due while another server operation held the slot: retried until its catch-up window ends.
    private DateTimeOffset? _busySlot;

    // How often the game had been started when that slot began to wait.
    private long _busySlotGameStarts;

    // The schedule as the previous check saw it, and when it last changed. The first check only records it.
    private ScheduleSignature? _signature;
    private DateTimeOffset? _scheduleChangedAt;
    private PostponedRestart? _postponed;

    public ScheduledRestartService(
        WrsmConfig config,
        ServerOperationsService operations,
        IServerProcessManager processes,
        IPlayerPresence presence,
        RestartCountdownService countdown,
        AuditLog audit,
        ILogger<ScheduledRestartService> logger,
        TimeProvider? timeProvider = null)
    {
        _config = config;
        _operations = operations;
        _processes = processes;
        _presence = presence;
        _countdown = countdown;
        _audit = audit;
        _logger = logger;
        _startedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
    }

    // True when this check started the restart (or the warned countdown that performs it). Skips and
    // postponements return false; a postponed restart is picked up again by the following checks.
    public async Task<bool> CheckOnceAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var schedule = _config.Operations.ScheduledRestart;
        TrackScheduleChanges(now, schedule);
        if (!schedule.Enabled)
        {
            _postponed = null;
            return false;
        }

        if (_postponed is { } postponed)
        {
            return await CheckPostponedAsync(now, schedule, postponed, cancellationToken);
        }

        if (!TryGetScheduledLocalNow(now, schedule, out var timeZone, out var localNow, out var scheduledTime))
        {
            _logger.LogWarning("Scheduled restart is misconfigured. Time={Time} TimeZone={TimeZone}", schedule.TimeOfDay, schedule.TimeZoneId);
            return false;
        }

        // A slot is handled once, whatever the outcome: it runs, or it is skipped with a reason. Slots are told apart by
        // their instant, so moving the time later on a day whose restart already ran still runs the new one.
        var slot = FindDueSlot(localNow.DateTime, timeZone, scheduledTime);
        if (slot is not { } due)
        {
            return false;
        }

        var dueAt = ScheduleClock.Instant(due.LocalTime, timeZone);
        if (_lastHandledSlot is { } handled && handled >= dueAt)
        {
            return false;
        }

        // Enabling the schedule, or moving its time to a moment that has just passed, sets it up for the next slot. It
        // never restarts a running server on the spot.
        if (_scheduleChangedAt is { } changedAt && dueAt < changedAt)
        {
            _lastHandledSlot = dueAt;
            _logger.LogInformation(
                "Scheduled restart slot {Slot:HH:mm} passed before the schedule was last changed; it applies from the next one.",
                due.LocalTime);
            return false;
        }

        // The handled slot lives in memory only. A slot that came due before this service started was either run by the
        // previous instance or fell while WRSM was down (a Windows reboot at the scheduled time, an installer upgrade);
        // catching it up now would restart a server that was only just brought back, so it is not run.
        if (dueAt < _startedAt)
        {
            _lastHandledSlot = dueAt;
            await SkipAsync(
                schedule,
                $"missed the scheduled time ({due.LocalTime:HH:mm}); WRSM was not running then, so the restart was not caught up on a server that has just been started.",
                cancellationToken);
            return false;
        }

        if (localNow.DateTime - due.LocalTime >= CatchUpWindow)
        {
            _lastHandledSlot = dueAt;
            var busy = _busySlot == dueAt;
            _busySlot = null;
            await SkipAsync(
                schedule,
                busy
                    ? $"missed the scheduled time ({due.LocalTime:HH:mm}); another server operation was in progress for the {(int)CatchUpWindow.TotalMinutes} minutes after it."
                    : $"missed the scheduled time ({due.LocalTime:HH:mm}); it was not checked within {(int)CatchUpWindow.TotalMinutes} minutes of it.",
                cancellationToken);
            return false;
        }

        // What the slot waited for started the game, so the day's restart has happened; another one would only disconnect
        // the players who have just come back.
        if (_busySlot == dueAt && !_operations.IsOperationActive && _operations.GameStartCount != _busySlotGameStarts)
        {
            _lastHandledSlot = dueAt;
            _busySlot = null;
            await SkipAsync(schedule, "the server was restarted by another operation while the scheduled restart waited for it.", cancellationToken);
            return false;
        }

        var previouslyHandled = _lastHandledSlot;
        _lastHandledSlot = dueAt;
        var outcome = await TriggerAsync(now, schedule, cancellationToken);
        if (outcome == TriggerOutcome.Busy)
        {
            // Nothing was done, so the slot stays due and the next checks try again within its catch-up window.
            _lastHandledSlot = previouslyHandled;
            if (_busySlot != dueAt)
            {
                _busySlot = dueAt;
                _busySlotGameStarts = _operations.GameStartCount;
                _logger.LogInformation("Scheduled restart is waiting: another server operation is in progress.");
            }

            return false;
        }

        _busySlot = null;
        return outcome == TriggerOutcome.Started;
    }

    // Records the schedule's enabled flag, time and time zone, and when any of them last changed.
    private void TrackScheduleChanges(DateTimeOffset now, WrsmScheduledRestartConfig schedule)
    {
        var current = new ScheduleSignature(schedule.Enabled, schedule.TimeOfDay?.Trim() ?? "", schedule.TimeZoneId?.Trim() ?? "");
        if (_signature is { } previous && previous != current)
        {
            _scheduleChangedAt = now;
        }

        _signature = current;
    }

    // The slot a check at localNow is responsible for: today's once its time has come, otherwise yesterday's
    // while it is still inside the catch-up window (a slot just before midnight outlives the date change).
    private static ScheduleSlot? FindDueSlot(DateTime localNow, TimeZoneInfo timeZone, TimeSpan scheduledTime)
    {
        var today = DateOnly.FromDateTime(localNow);
        var todayAt = ScheduleClock.LocalTimeOn(today, timeZone, scheduledTime);
        if (localNow >= todayAt)
        {
            return new ScheduleSlot(today, todayAt);
        }

        var yesterday = today.AddDays(-1);
        var yesterdayAt = ScheduleClock.LocalTimeOn(yesterday, timeZone, scheduledTime);
        return localNow - yesterdayAt < CatchUpWindow ? new ScheduleSlot(yesterday, yesterdayAt) : null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    return;
                }

                await CheckOnceAsync(DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Scheduled restart check failed.");
            }
        }
    }

    private async Task<TriggerOutcome> TriggerAsync(
        DateTimeOffset now,
        WrsmScheduledRestartConfig schedule,
        CancellationToken cancellationToken)
    {
        // A manual countdown already told the players a restart is coming; a second restart on top of it
        // would be a double restart.
        if (_countdown.Pending is not null)
        {
            await SkipAsync(schedule, "a restart countdown is already pending.", cancellationToken);
            return TriggerOutcome.NotStarted;
        }

        // Another operation (a stop, an update, a restore) is running: wait for it rather than give up the day.
        if (_operations.IsOperationActive)
        {
            return TriggerOutcome.Busy;
        }

        var game = await TryProbeGameAsync(schedule, cancellationToken);
        if (game is null)
        {
            return TriggerOutcome.NotStarted;
        }

        // The schedule restarts a running server; it never starts one that is stopped (maybe on purpose).
        if (game.State != ManagedProcessState.Running)
        {
            await SkipAsync(schedule, "the server is not running.", cancellationToken);
            return TriggerOutcome.NotStarted;
        }

        if (schedule.WhenPlayersOnline == ScheduledRestartPlayerPolicy.Force)
        {
            return await RestartNowAsync(schedule, null, cancellationToken);
        }

        var presence = await _presence.GetAsync(cancellationToken);
        if (!presence.Known)
        {
            return await RestartNowAsync(
                schedule,
                "Player presence unknown (WindrosePlus data unavailable); restarting.",
                cancellationToken);
        }

        if (presence.OnlineCount == 0)
        {
            return await RestartNowAsync(schedule, null, cancellationToken);
        }

        return schedule.WhenPlayersOnline == ScheduledRestartPlayerPolicy.WarnThenRestart
            ? await WarnThenRestartAsync(now, schedule, presence, game.ProcessId, cancellationToken)
            : await PostponeAsync(now, schedule, presence, game.ProcessId, null, cancellationToken);
    }

    private async Task<bool> CheckPostponedAsync(
        DateTimeOffset now,
        WrsmScheduledRestartConfig schedule,
        PostponedRestart postponed,
        CancellationToken cancellationToken)
    {
        if (_countdown.Pending is not null)
        {
            _postponed = null;
            await SkipAsync(schedule, "a restart countdown is already pending.", cancellationToken);
            return false;
        }

        // Another operation is running: what it leaves behind decides what happens to this restart.
        if (_operations.IsOperationActive)
        {
            return false;
        }

        ManagedProcessSnapshot game;
        try
        {
            game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without a process state there is nothing safe to decide; the next minute probes again and the
            // postponement deadline still applies.
            _logger.LogWarning(ex, "Could not probe the server while a scheduled restart is postponed.");
            return false;
        }

        if (game.State != ManagedProcessState.Running)
        {
            _postponed = null;
            await SkipAsync(schedule, "the server is no longer running.", cancellationToken);
            return false;
        }

        // Another game process than the one that was postponed: an admin (or Auto Restart) has restarted the server
        // since, so the restart this postponement waits for has already happened.
        if (postponed.ProcessId is { } postponedProcessId &&
            game.ProcessId is { } currentProcessId &&
            postponedProcessId != currentProcessId)
        {
            _postponed = null;
            await SkipAsync(
                schedule,
                $"the server was restarted while the restart was postponed (PID {postponedProcessId} is now {currentProcessId}).",
                cancellationToken);
            return false;
        }

        var presence = await _presence.GetAsync(cancellationToken);
        if (!presence.Known)
        {
            _postponed = null;
            return await RestartPostponedNowAsync(
                schedule,
                postponed,
                "Player presence unknown (WindrosePlus data unavailable); restarting.",
                cancellationToken);
        }

        if (presence.OnlineCount == 0)
        {
            _postponed = null;
            _logger.LogInformation("The server is empty; running the postponed scheduled restart.");
            return await RestartPostponedNowAsync(schedule, postponed, null, cancellationToken);
        }

        if (now >= postponed.Deadline)
        {
            _postponed = null;
            await SkipAsync(
                schedule,
                $"players online ({presence.OnlineCount}) after waiting {schedule.MaxPostponeMinutes} minutes.",
                cancellationToken);
        }

        return false;
    }

    // A busy refusal of the postponed restart keeps it postponed, so the next check tries again before its deadline.
    private async Task<bool> RestartPostponedNowAsync(
        WrsmScheduledRestartConfig schedule,
        PostponedRestart postponed,
        string? note,
        CancellationToken cancellationToken)
    {
        var outcome = await RestartNowAsync(schedule, note, cancellationToken);
        if (outcome == TriggerOutcome.Busy)
        {
            _postponed = postponed;
            return false;
        }

        return outcome == TriggerOutcome.Started;
    }

    private async Task<TriggerOutcome> PostponeAsync(
        DateTimeOffset now,
        WrsmScheduledRestartConfig schedule,
        PlayerPresence presence,
        int? processId,
        string? note,
        CancellationToken cancellationToken)
    {
        if (schedule.MaxPostponeMinutes <= 0)
        {
            await SkipAsync(
                schedule,
                $"players online ({presence.OnlineCount}) and postponing is disabled (maxPostponeMinutes is 0){note}.",
                cancellationToken);
            return TriggerOutcome.NotStarted;
        }

        _postponed = new PostponedRestart(now.AddMinutes(schedule.MaxPostponeMinutes), processId);
        var message =
            $"Players online ({presence.OnlineCount}); restart postponed for up to {schedule.MaxPostponeMinutes} minutes{note}.";
        _logger.LogInformation("Scheduled restart postponed: {Message}", message);
        await AuditAsync(schedule, PostponedAction, true, message, cancellationToken);
        return TriggerOutcome.NotStarted;
    }

    private async Task<TriggerOutcome> WarnThenRestartAsync(
        DateTimeOffset now,
        WrsmScheduledRestartConfig schedule,
        PlayerPresence presence,
        int? processId,
        CancellationToken cancellationToken)
    {
        var warnings = RestartCountdownService.NormalizeWarningMinutes(schedule.WarningMinutes);
        if (warnings.Length == 0)
        {
            _logger.LogWarning("Scheduled restart policy is WarnThenRestart but no valid warningMinutes are configured.");
            return await PostponeAsync(now, schedule, presence, processId, "; no warning minutes are configured", cancellationToken);
        }

        var start = await _countdown.StartAsync(
            warnings[0],
            schedule.UpdateFirst,
            schedule.Actor,
            "Scheduled restart.",
            RestartCountdownService.SourceSchedule,
            cancellationToken);
        switch (start.Outcome)
        {
            case RestartCountdownStartOutcome.Started when start.FirstWarningSent:
                return TriggerOutcome.Started;
            case RestartCountdownStartOutcome.Started:
                // Never restart an occupied server on a warning nobody received.
                var failure = start.Pending?.LastWarningError ?? "unknown error";
                _logger.LogWarning("Scheduled restart warning could not be delivered: {Error}", failure);
                await _countdown.CancelAsync(schedule.Actor, cancellationToken, announce: false);
                return await PostponeAsync(
                    now,
                    schedule,
                    presence,
                    processId,
                    $"; the restart warning could not be delivered ({failure})",
                    cancellationToken);
            case RestartCountdownStartOutcome.MessagingUnavailable:
                // The policy promised a warning that cannot be given, so it behaves as "wait until empty" and the
                // audit entry says why.
                var reason = start.Error ?? WindrosePlusCommandCatalog.NoBroadcastMessage;
                _logger.LogWarning("Scheduled restart cannot warn players: {Reason}", reason);
                return await PostponeAsync(
                    now,
                    schedule,
                    presence,
                    processId,
                    $"; no warning was given: {TrimTrailingPeriod(reason)}",
                    cancellationToken);
            case RestartCountdownStartOutcome.AlreadyPending:
                await SkipAsync(schedule, "a restart countdown is already pending.", cancellationToken);
                return TriggerOutcome.NotStarted;
            case RestartCountdownStartOutcome.OperationActive:
                // Nothing was started; the slot stays due within its catch-up window.
                return TriggerOutcome.Busy;
            case RestartCountdownStartOutcome.NotRunning:
                await SkipAsync(schedule, "the server is not running.", cancellationToken);
                return TriggerOutcome.NotStarted;
            default:
                await SkipAsync(
                    schedule,
                    start.Error ?? "the server state could not be determined.",
                    cancellationToken);
                return TriggerOutcome.NotStarted;
        }
    }

    private static string TrimTrailingPeriod(string text)
    {
        return text.TrimEnd().TrimEnd('.');
    }

    private async Task<TriggerOutcome> RestartNowAsync(
        WrsmScheduledRestartConfig schedule,
        string? note,
        CancellationToken cancellationToken)
    {
        if (note is not null)
        {
            _logger.LogWarning("Scheduled restart: {Note}", note);
            await AuditAsync(schedule, StartedAction, true, note, cancellationToken);
        }

        var result = await _operations.RestartAsync(schedule.Actor, schedule.UpdateFirst, cancellationToken);
        if (ServerOperationsService.IsBusyRejection(result))
        {
            return TriggerOutcome.Busy;
        }

        if (!result.Success)
        {
            _logger.LogWarning("Scheduled restart-with-update failed: {Message}", result.Message);
        }

        return TriggerOutcome.Started;
    }

    private async Task<ManagedProcessSnapshot?> TryProbeGameAsync(
        WrsmScheduledRestartConfig schedule,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Scheduled restart could not determine whether the server is running.");
            await AuditAsync(
                schedule,
                SkippedAction,
                false,
                $"Skipped: could not determine whether the server is running ({ex.Message}).",
                cancellationToken);
            return null;
        }
    }

    private async Task SkipAsync(WrsmScheduledRestartConfig schedule, string reason, CancellationToken cancellationToken)
    {
        _logger.LogWarning("Scheduled restart skipped for today: {Reason}", reason);
        await AuditAsync(schedule, SkippedAction, false, $"Skipped: {reason}", cancellationToken);
    }

    private Task AuditAsync(
        WrsmScheduledRestartConfig schedule,
        string action,
        bool success,
        string message,
        CancellationToken cancellationToken)
    {
        return _audit.AppendAsync(
            new AuditEntry(DateTimeOffset.UtcNow, schedule.Actor, action, "server", success, message, 0),
            cancellationToken);
    }

    private static bool TryGetScheduledLocalNow(
        DateTimeOffset now,
        WrsmScheduledRestartConfig schedule,
        out TimeZoneInfo timeZone,
        out DateTimeOffset localNow,
        out TimeSpan scheduledTime)
    {
        localNow = default;
        scheduledTime = default;
        timeZone = TimeZoneInfo.Utc;
        if (!TimeSpan.TryParse(schedule.TimeOfDay, out scheduledTime) ||
            scheduledTime < TimeSpan.Zero ||
            scheduledTime >= TimeSpan.FromDays(1))
        {
            return false;
        }

        if (!TimeZoneResolver.TryResolve(schedule.TimeZoneId, out timeZone))
        {
            return false;
        }

        localNow = TimeZoneInfo.ConvertTime(now, timeZone);
        return true;
    }

    // ProcessId is the game process that was running when the restart was postponed, when it was known.
    private sealed record PostponedRestart(DateTimeOffset Deadline, int? ProcessId);

    private readonly record struct ScheduleSignature(bool Enabled, string TimeOfDay, string TimeZoneId);

    private enum TriggerOutcome
    {
        // The restart, or the warned countdown that performs it, was started.
        Started,

        // Skipped or postponed, with its own audit entry.
        NotStarted,

        // Another server operation held the slot, so nothing was done.
        Busy
    }

    // One day's restart: the date it belongs to and the wall-clock time it is due.
    private readonly record struct ScheduleSlot(DateOnly Date, DateTime LocalTime);
}
