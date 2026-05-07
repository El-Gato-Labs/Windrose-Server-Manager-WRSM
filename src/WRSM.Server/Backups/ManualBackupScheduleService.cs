using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WRSM.Server.Audit;
using WRSM.Server.Config;

namespace WRSM.Server.Backups;

public sealed class ManualBackupScheduleService : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly WrsmConfig _config;
    private readonly IManualBackupRunner _backups;
    private readonly AuditLog _audit;
    private readonly ILogger<ManualBackupScheduleService> _logger;
    private DateTimeOffset? _lastHourlyRun;
    private DateOnly? _lastDailyRunDate;

    public ManualBackupScheduleService(
        WrsmConfig config,
        IManualBackupRunner backups,
        AuditLog audit,
        ILogger<ManualBackupScheduleService> logger)
    {
        _config = config;
        _backups = backups;
        _audit = audit;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ManualBackupMode>> CheckOnceAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var triggered = new List<ManualBackupMode>();
        if (!TryGetLocalNow(now, out var localNow))
        {
            _logger.LogWarning("Manual backup scheduler is misconfigured. TimeZone={TimeZone}", _config.Backups.TimeZoneId);
            return triggered;
        }

        if (ShouldRunHourly(localNow))
        {
            await RunScheduledBackupAsync(ManualBackupMode.Hourly, cancellationToken);
            _lastHourlyRun = localNow;
            triggered.Add(ManualBackupMode.Hourly);
        }

        if (ShouldRunDaily(localNow))
        {
            await RunScheduledBackupAsync(ManualBackupMode.Daily, cancellationToken);
            _lastDailyRunDate = DateOnly.FromDateTime(localNow.DateTime);
            triggered.Add(ManualBackupMode.Daily);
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

    private bool ShouldRunHourly(DateTimeOffset localNow)
    {
        if (!_config.Backups.HourlyEnabled)
        {
            return false;
        }

        var minute = Math.Clamp(_config.Backups.HourlyMinute, 0, 59);
        if (localNow.Minute != minute)
        {
            return false;
        }

        return _lastHourlyRun is null ||
            _lastHourlyRun.Value.Year != localNow.Year ||
            _lastHourlyRun.Value.DayOfYear != localNow.DayOfYear ||
            _lastHourlyRun.Value.Hour != localNow.Hour;
    }

    private bool ShouldRunDaily(DateTimeOffset localNow)
    {
        if (!_config.Backups.DailyEnabled || !TimeSpan.TryParse(_config.Backups.DailyTimeOfDay, out var dailyTime))
        {
            return false;
        }

        var localDate = DateOnly.FromDateTime(localNow.DateTime);
        if (_lastDailyRunDate == localDate)
        {
            return false;
        }

        var scheduledAt = localNow.Date + dailyTime;
        return localNow.DateTime >= scheduledAt && localNow.DateTime < scheduledAt.Add(CheckInterval);
    }

    private async Task RunScheduledBackupAsync(ManualBackupMode mode, CancellationToken cancellationToken)
    {
        var result = await _backups.RunAsync(mode, cancellationToken);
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
    }

    private bool TryGetLocalNow(DateTimeOffset now, out DateTimeOffset localNow)
    {
        localNow = default;
        try
        {
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(_config.Backups.TimeZoneId);
            localNow = TimeZoneInfo.ConvertTime(now, timeZone);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }
    }
}
