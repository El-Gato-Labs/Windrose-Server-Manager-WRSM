using Microsoft.Extensions.Logging;
using WRSM.Server.Config;

namespace WRSM.Server.Operations;

public sealed class ScheduledRestartService : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    private readonly WrsmConfig _config;
    private readonly ServerOperationsService _operations;
    private readonly ILogger<ScheduledRestartService> _logger;
    private DateOnly? _lastTriggeredLocalDate;

    public ScheduledRestartService(
        WrsmConfig config,
        ServerOperationsService operations,
        ILogger<ScheduledRestartService> logger)
    {
        _config = config;
        _operations = operations;
        _logger = logger;
    }

    public async Task<bool> CheckOnceAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var schedule = _config.Operations.ScheduledRestart;
        if (!schedule.Enabled)
        {
            return false;
        }

        if (!TryGetScheduledLocalNow(now, schedule, out var localNow, out var scheduledTime))
        {
            _logger.LogWarning("Scheduled restart is misconfigured. Time={Time} TimeZone={TimeZone}", schedule.TimeOfDay, schedule.TimeZoneId);
            return false;
        }

        var localDate = DateOnly.FromDateTime(localNow.DateTime);
        if (_lastTriggeredLocalDate == localDate)
        {
            return false;
        }

        var scheduledAt = localNow.Date + scheduledTime;
        if (localNow.DateTime < scheduledAt || localNow.DateTime >= scheduledAt.Add(CheckInterval))
        {
            return false;
        }

        _lastTriggeredLocalDate = localDate;
        var result = await _operations.RestartAsync(schedule.Actor, schedule.UpdateFirst, cancellationToken);
        if (!result.Success)
        {
            _logger.LogWarning("Scheduled restart-with-update failed: {Message}", result.Message);
        }

        return true;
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

    private static bool TryGetScheduledLocalNow(
        DateTimeOffset now,
        WrsmScheduledRestartConfig schedule,
        out DateTimeOffset localNow,
        out TimeSpan scheduledTime)
    {
        localNow = default;
        scheduledTime = default;
        if (!TimeSpan.TryParse(schedule.TimeOfDay, out scheduledTime))
        {
            return false;
        }

        try
        {
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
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
