using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

public sealed class WrsmLiveMapRelayService : BackgroundService
{
    private readonly WrsmConfig _config;
    private readonly IWindrosePlusClient _windrose;
    private readonly IWindrosePlusDataFiles _dataFiles;
    private readonly ILogger<WrsmLiveMapRelayService> _logger;

    public WrsmLiveMapRelayService(
        WrsmConfig config,
        IWindrosePlusClient windrose,
        IWindrosePlusDataFiles dataFiles,
        ILogger<WrsmLiveMapRelayService> logger)
    {
        _config = config;
        _windrose = windrose;
        _dataFiles = dataFiles;
        _logger = logger;
    }

    public async Task<bool> PollOnceAsync(CancellationToken cancellationToken)
    {
        if (!_config.LiveMapRelay.Enabled)
        {
            return false;
        }

        var mapRead = await WindroseWrsmMap.TryReadAsync(
            _windrose,
            cancellationToken,
            WindrosePlusTimeout.CommandTimeout(_config));
        var snapshot = mapRead.Snapshot;
        var layout = await WindroseWrsmLayout.ReadAsync(
            _windrose,
            cancellationToken,
            WindrosePlusTimeout.OptionalReadTimeout(_config));
        var hasLiveMap = snapshot.Players.Count > 0 || snapshot.Mobs.Count > 0 || snapshot.Resources.Count > 0;
        var hasLayout = layout is { Landmasses.Count: > 0 };
        if (!hasLiveMap && !hasLayout)
        {
            return false;
        }

        if (hasLiveMap)
        {
            await _dataFiles.WriteWrsmLiveMapAsync(
                new WindroseLiveMap(
                    snapshot.Players,
                    snapshot.Mobs,
                    snapshot.Resources,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                cancellationToken);
        }

        if (layout is { Landmasses.Count: > 0 } currentLayout)
        {
            await _dataFiles.WriteWrsmMapLayoutAsync(
                currentLayout with { GeneratedAt = DateTimeOffset.UtcNow },
                cancellationToken);
        }

        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Clamp(_config.LiveMapRelay.IntervalMilliseconds, 250, 10_000));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WRSM live map relay poll failed.");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
