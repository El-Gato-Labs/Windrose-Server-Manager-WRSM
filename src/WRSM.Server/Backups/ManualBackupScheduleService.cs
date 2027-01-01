using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Operations;

namespace WRSM.Server.Backups;

// Runs the hourly and daily backups. Each run belongs to a slot (an hour's backup minute, a day's backup time) that is
// due from its time until its catch-up window ends, so a check that lands late (a long hourly backup ahead of it, timer
// drift, a busy host) still runs it, and a slot is never run twice. Slots are instants, so a clock change neither
// skips nor repeats a daily backup.
public sealed class ManualBackupScheduleService : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    // A daily backup that was not checked on time still runs within this window of its time, across midnight too.
    internal static readonly TimeSpan DailyCatchUpWindow = TimeSpan.FromHours(6);

    // A failed daily backup is tried once more, no sooner than this after the failure.
    internal static readonly TimeSpan DailyRetryDelay = TimeSpan.FromMinutes(15);

    private readonly WrsmConfig _config;
    private readonly IManualBackupRunner _backups;
    private readonly ServerOperationStore _operations;
    private readonly AuditLog _audit;
    private readonly ILogger<ManualBackupScheduleService> _logger;
    private readonly DateTimeOffset _startedAt;

    // Each is the instant a slot came due. Handled slots are run (or passed over) and never run again; a pending slot
    // came due while a server operation was active and runs once it ends.
    private DateTimeOffset? _lastHourlySlot;
    private DateTimeOffset? _pendingHourlySlot;
    private DateTimeOffset? _lastDailySlot;
    private DateTimeOffset? _pendingDailySlot;
    private DailyRetry? _dailyRetry;

    public ManualBackupScheduleService(
        WrsmConfig config,
        IManualBackupRunner backups,
        ServerOperationStore operations,
        AuditLog audit,
        ILogger<ManualBackupScheduleService> logger,
        TimeProvider? timeProvider = null)
    {
        _config = config;
        _backups = backups;
        _operations = operations;
        _audit = audit;
        _logger = logger;
        _startedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
    }

    public async Task<IReadOnlyList<ManualBackupMode>> CheckOnceAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var triggered = new List<ManualBackupMode>();
        if (!TimeZoneResolver.TryResolve(_config.Backups.TimeZoneId, out var timeZone))
        {
            _logger.LogWarning("Manual backup scheduler is misconfigured. TimeZone={TimeZone}", _config.Backups.TimeZoneId);
            return triggered;
        }

        var localNow = TimeZoneInfo.ConvertTime(now, timeZone);

        // A run that comes due while a server operation (stop, update, restore) is active is deferred, not dropped:
        // it stays pending and is retried on every following check until the operation ends.
        if ((_pendingHourlySlot ?? DueHourlySlot(localNow)) is { } hourlySlot)
        {
            if (IsServerOperationActive(ManualBackupMode.Hourly, alreadyDeferred: _pendingHourlySlot is not null))
            {
                _pendingHourlySlot = hourlySlot;
            }
            else
            {
                _pendingHourlySlot = null;
                // The current hour's slot counts as handled too when a deferred one runs late into it.
                _lastHourlySlot = Latest(hourlySlot, LatestHourlySlotStart(localNow));
                await RunScheduledBackupAsync(ManualBackupMode.Hourly, cancellationToken);
                triggered.Add(ManualBackupMode.Hourly);
            }
        }

        if ((_pendingDailySlot ?? DueDailySlot(now, localNow, timeZone) ?? DueDailyRetry(now)) is { } dailySlot)
        {
            if (IsServerOperationActive(ManualBackupMode.Daily, alreadyDeferred: _pendingDailySlot is not null))
            {
                _pendingDailySlot = dailySlot;
            }
            else
            {
                _pendingDailySlot = null;
                _lastDailySlot = Latest(dailySlot, _lastDailySlot);
                var isRetry = _dailyRetry?.Slot == dailySlot;
                _dailyRetry = null;
                var success = await RunScheduledBackupAsync(ManualBackupMode.Daily, cancellationToken);
                if (!success && !isRetry)
                {
                    _dailyRetry = new DailyRetry(dailySlot, now + DailyRetryDelay);
                    _logger.LogInformation(
                        "The daily backup failed; it is tried once more after {RetryAt:u}.",
                        _dailyRetry.NotBefore);
                }

                triggered.Add(ManualBackupMode.Daily);
            }
        }

        return triggered;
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
                _logger.LogError(ex, "Manual backup schedule check failed.");
            }
        }
    }

    // The hour's slot runs any time from its minute until the hour ends. A slot that came due before this service
    // started is not caught up: the next hour brings a fresh one soon enough.
    private DateTimeOffset? DueHourlySlot(DateTimeOffset localNow)
    {
        if (!_config.Backups.HourlyEnabled)
        {
            return null;
        }

        var slot = HourStart(localNow).AddMinutes(HourlyMinute());
        if (localNow < slot || _lastHourlySlot >= slot)
        {
            return null;
        }

        if (slot < _startedAt)
        {
            _lastHourlySlot = slot;
            return null;
        }

        return slot;
    }

    // The start of the most recent hourly slot at localNow: this hour's once its minute has come, otherwise the last hour's.
    private DateTimeOffset LatestHourlySlotStart(DateTimeOffset localNow)
    {
        var slot = HourStart(localNow).AddMinutes(HourlyMinute());
        return localNow >= slot ? slot : slot.AddHours(-1);
    }

    private int HourlyMinute()
    {
        return Math.Clamp(_config.Backups.HourlyMinute, 0, 59);
    }

    // The top of the wall-clock hour localNow is in, as an instant. The two hours a fall-back repeats are two instants.
    private static DateTimeOffset HourStart(DateTimeOffset localNow)
    {
        return new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day, localNow.Hour, 0, 0, localNow.Offset);
    }

    // The most recent daily slot that is due: its time has come and its catch-up window has not ended. One that came
    // due before this service started is caught up only when no restorable daily backup was taken since its time; when
    // that cannot be told, it is not caught up, because WRSM may have run it just before it restarted.
    private DateTimeOffset? DueDailySlot(DateTimeOffset now, DateTimeOffset localNow, TimeZoneInfo timeZone)
    {
        if (!_config.Backups.DailyEnabled || !TryParseTimeOfDay(_config.Backups.DailyTimeOfDay, out var dailyTime))
        {
            return null;
        }

        var today = DateOnly.FromDateTime(localNow.DateTime);
        DateTimeOffset? due = null;
        foreach (var date in new[] { today, today.AddDays(-1) })
        {
            var slot = ScheduleClock.Instant(ScheduleClock.LocalTimeOn(date, timeZone, dailyTime), timeZone);
            if (slot <= now && now - slot < DailyCatchUpWindow)
            {
                due = slot;
                break;
            }
        }

        if (due is not { } dueSlot || _lastDailySlot >= dueSlot)
        {
            return null;
        }

        if (dueSlot < _startedAt && _backups.HasRestorableBackupSince(ManualBackupMode.Daily, dueSlot) is not false)
        {
            _lastDailySlot = dueSlot;
            return null;
        }

        return dueSlot;
    }

    private DateTimeOffset? DueDailyRetry(DateTimeOffset now)
    {
        if (_dailyRetry is not { } retry || now < retry.NotBefore)
        {
            return null;
        }

        if (!_config.Backups.DailyEnabled || now - retry.Slot >= DailyCatchUpWindow)
        {
            _dailyRetry = null;
            return null;
        }

        return retry.Slot;
    }

    private static bool TryParseTimeOfDay(string? text, out TimeSpan timeOfDay)
    {
        return TimeSpan.TryParse(text, out timeOfDay) && timeOfDay >= TimeSpan.Zero && timeOfDay < TimeSpan.FromDays(1);
    }

    private static DateTimeOffset Latest(DateTimeOffset value, DateTimeOffset? other)
    {
        return other is { } second && second > value ? second : value;
    }

    private bool IsServerOperationActive(ManualBackupMode mode, bool alreadyDeferred)
    {
        var active = _operations.GetState().ActiveOperation;
        if (active is null)
        {
            return false;
        }

        if (!alreadyDeferred)
        {
            _logger.LogInformation(
                "Skipping scheduled {Mode} backup while a {Operation} server operation is active; it will be retried on the next check.",
                mode,
                active.Kind);
        }

        return true;
    }

    // Returns whether the backup succeeded. A run that throws is a failed run, audited like one.
    private async Task<bool> RunScheduledBackupAsync(ManualBackupMode mode, CancellationToken cancellationToken)
    {
        ManualBackupRunResult result;
        try
        {
            result = await _backups.RunAsync(mode, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Scheduled {Mode} backup failed.", mode);
            result = new ManualBackupRunResult(false, $"Backup failed: {ex.Message}", "", "", Complete: false);
        }

        if (!result.Success)
        {
            _logger.LogWarning("Scheduled {Mode} backup did not succeed: {Message}", mode, result.Message);
        }

        await _audit.AppendAsync(
            new AuditEntry(
                DateTimeOffset.UtcNow,
                _config.Backups.Actor,
                "backups.scheduled.run",
                mode.ToString(),
                result.Success,
                result.Message,
                0),
            CancellationToken.None);
        return result.Success;
    }

    private sealed record DailyRetry(DateTimeOffset Slot, DateTimeOffset NotBefore);
}
