using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

// Keeps wrsm_live_map.json and wrsm_world_layout.json current for plugins that do not write them themselves. The WRSM
// plugin writes both files itself; while its live-map feed is fresh this service does nothing, because every RCON
// call holds the WindrosePlus dashboard for a second or two and wrsm.map walks every actor on the game thread.
// This service is the only place that sends wrsm.map and wrsm.layout.
public sealed class WrsmLiveMapRelayService : BackgroundService
{
    // RCON fallback cadence: wrsm.map follows the poll interval while someone is online and slows down when nobody is;
    // wrsm.layout describes terrain, which does not change while the server runs.
    public static readonly TimeSpan EmptyMapPollInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan LayoutPollInterval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LayoutRetryInterval = TimeSpan.FromSeconds(60);

    // The plugin feed must stay non-fresh this long before RCON polling starts, so a hiccup in the plugin's writes does
    // not turn into a burst of RCON calls.
    public static readonly TimeSpan PluginFeedGracePeriod = TimeSpan.FromSeconds(10);

    private readonly WrsmConfig _config;
    private readonly IWindrosePlusClient _windrose;
    private readonly IWindrosePlusDataFiles _dataFiles;
    private readonly ILogger<WrsmLiveMapRelayService> _logger;
    private readonly TimeProvider _time;

    private bool? _usingPluginFeed;
    private long? _feedNotFreshSince;
    private long? _lastMapPollAt;
    private TimeSpan _mapPollInterval;
    private long? _lastLayoutAttemptAt;
    private TimeSpan _layoutInterval;

    public WrsmLiveMapRelayService(
        WrsmConfig config,
        IWindrosePlusClient windrose,
        IWindrosePlusDataFiles dataFiles,
        ILogger<WrsmLiveMapRelayService> logger,
        TimeProvider? timeProvider = null)
    {
        _config = config;
        _windrose = windrose;
        _dataFiles = dataFiles;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    // True when a file was written this poll.
    public async Task<bool> PollOnceAsync(CancellationToken cancellationToken)
    {
        if (!_config.LiveMapRelay.Enabled)
        {
            return false;
        }

        var feed = _dataFiles.ReadPluginFeed();
        if (feed.IsFresh)
        {
            _feedNotFreshSince = null;
            LogModeChange(feed);
            return false;
        }

        if (_usingPluginFeed == true)
        {
            _feedNotFreshSince ??= _time.GetTimestamp();
            if (_time.GetElapsedTime(_feedNotFreshSince.Value) < PluginFeedGracePeriod)
            {
                return false;
            }
        }

        LogModeChange(feed);

        WindroseWrsmMapReadResult? mapRead = null;
        if (IsDue(_lastMapPollAt, _mapPollInterval))
        {
            mapRead = await WindroseWrsmMap.TryReadAsync(
                _windrose,
                cancellationToken,
                WindrosePlusTimeout.CommandTimeout(_config));
            _lastMapPollAt = _time.GetTimestamp();
            _mapPollInterval = mapRead.Snapshot.Players.Count > 0 ? TimeSpan.Zero : EmptyMapPollInterval;
        }

        WindroseMapLayout? layout = null;
        if (IsDue(_lastLayoutAttemptAt, _layoutInterval))
        {
            if (PluginLayoutIsCurrent())
            {
                _layoutInterval = LayoutPollInterval;
            }
            else
            {
                layout = await WindroseWrsmLayout.ReadAsync(
                    _windrose,
                    cancellationToken,
                    WindrosePlusTimeout.OptionalReadTimeout(_config));
                _layoutInterval = layout is { Landmasses.Count: > 0 } ? LayoutPollInterval : LayoutRetryInterval;
            }

            _lastLayoutAttemptAt = _time.GetTimestamp();
        }

        // wrsm.map answering with nobody online is a result too: the snapshot is written empty so readers can tell
        // "nobody is online" from "the relay is not running" without asking the server themselves.
        var hasLiveMap = mapRead is { Available: true };
        var hasLayout = layout is { Landmasses.Count: > 0 };
        if (!hasLiveMap && !hasLayout)
        {
            return false;
        }

        // The plugin may have started writing while the RCON calls were in flight; its file wins.
        if (_dataFiles.ReadPluginFeed().IsFresh)
        {
            return false;
        }

        if (hasLiveMap)
        {
            var snapshot = mapRead!.Snapshot;
            await _dataFiles.WriteWrsmLiveMapAsync(
                new WindroseLiveMap(
                    snapshot.Players,
                    snapshot.Mobs,
                    snapshot.Resources,
                    _time.GetUtcNow().ToUnixTimeSeconds()),
                cancellationToken);
        }

        if (layout is { Landmasses.Count: > 0 } currentLayout && !PluginLayoutIsCurrent())
        {
            await _dataFiles.WriteWrsmMapLayoutAsync(
                currentLayout with { GeneratedAt = _time.GetUtcNow() },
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
                await Task.Delay(interval, _time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    // Intervals run on the monotonic clock; only the file timestamps below are wall-clock.
    private bool IsDue(long? lastAt, TimeSpan interval)
    {
        return lastAt is null || _time.GetElapsedTime(lastAt.Value) >= interval;
    }

    private bool PluginLayoutIsCurrent()
    {
        return _dataFiles.ReadPluginLayoutGeneratedAt() is { } generatedAt &&
            _time.GetUtcNow() - generatedAt < LayoutPollInterval;
    }

    private void LogModeChange(WrsmPluginFeed feed)
    {
        if (_usingPluginFeed == feed.IsFresh)
        {
            return;
        }

        _usingPluginFeed = feed.IsFresh;
        if (feed.IsFresh)
        {
            _logger.LogInformation(
                "WRSM live map is fed by the WRSM plugin (version {PluginVersion}, every {IntervalSeconds}s); RCON polling is paused.",
                feed.PluginVersion ?? "unknown",
                feed.IntervalSeconds);
            return;
        }

        _logger.LogInformation(
            "WRSM plugin live map feed is {FeedState}; polling wrsm.map over RCON (every {EmptyPollSeconds}s while no players are online) and wrsm.layout at most every {LayoutPollMinutes} min.",
            feed.State.ToString().ToLowerInvariant(),
            (int)EmptyMapPollInterval.TotalSeconds,
            (int)LayoutPollInterval.TotalMinutes);
    }
}
