using Microsoft.Extensions.Logging;
using WRSM.Server.Api;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

// Who is online right now. Known=false means WindrosePlus could not tell us: that is never reported as zero players.
public sealed record PlayerPresence(bool Known, int OnlineCount, IReadOnlyList<string> Names, string Source)
{
    public static PlayerPresence Unknown(string source)
    {
        return new PlayerPresence(false, 0, Array.Empty<string>(), source);
    }
}

public interface IPlayerPresence
{
    Task<PlayerPresence> GetAsync(CancellationToken cancellationToken);
}

// One read of the live player list: the players to treat as online, whether WindrosePlus answered the live
// query, and whether a recent server_status file backs the answer when it did not.
// OnlineCount includes connected players that have no position yet and so are missing from Players.
public sealed record LivePlayerRead(
    IReadOnlyList<WindrosePlayer> Players,
    bool LiveAvailable,
    bool StatusFileFresh,
    int OnlineCount = 0);

// Single owner of the "who is online" rules, shared by GET /api/v1/players and the restart policies.
public sealed class PlayerPresenceService : IPlayerPresence
{
    public const string LiveSource = "windroseplus-live";
    public const string PluginFeedSource = "wrsm-plugin-feed";
    public const string StatusFileSource = "windroseplus-status-file";
    public const string UnavailableSource = "unavailable";

    private readonly WrsmConfig _config;
    private readonly IWindrosePlusClient _windrose;
    private readonly IWindrosePlusDataFiles _dataFiles;
    private readonly ILogger<PlayerPresenceService> _logger;

    public PlayerPresenceService(
        WrsmConfig config,
        IWindrosePlusClient windrose,
        IWindrosePlusDataFiles dataFiles,
        ILogger<PlayerPresenceService> logger)
    {
        _config = config;
        _windrose = windrose;
        _dataFiles = dataFiles;
        _logger = logger;
    }

    public async Task<PlayerPresence> GetAsync(CancellationToken cancellationToken)
    {
        LivePlayerRead read;
        try
        {
            read = await ReadLivePlayersAsync(WindrosePlusTimeout.CommandTimeout(_config), cancellationToken);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Player presence could not be read.");
            return PlayerPresence.Unknown(UnavailableSource);
        }

        var names = read.Players
            .Select(static player => player.Name)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .ToArray();
        if (read.LiveAvailable)
        {
            return new PlayerPresence(true, Math.Max(read.Players.Count, read.OnlineCount), names, LiveSource);
        }

        // WindrosePlus did not answer the live query. The plugin's own player list is as good as the one wrsm.players
        // returns, only seconds older.
        if (_dataFiles.ReadPluginFeed().LiveMap is { } feed)
        {
            return new PlayerPresence(
                true,
                feed.Players.Count,
                feed.Players.Select(static player => player.Name).Where(static name => !string.IsNullOrWhiteSpace(name)).ToArray(),
                PluginFeedSource);
        }

        // A recent status file is still a first-hand observation;
        // the known-players roster is history, so it never counts as "nobody is online".
        return read.StatusFileFresh
            ? new PlayerPresence(true, read.Players.Count, names, StatusFileSource)
            : PlayerPresence.Unknown(UnavailableSource);
    }

    // The players for a page. The WRSM plugin writes the list wrsm.players would return to a file every few seconds, so
    // while that file is fresh the game is not asked: a command takes seconds, and holds up every other request to
    // WindrosePlus until it is answered.
    public async Task<LivePlayerRead> ReadPagePlayersAsync(CancellationToken cancellationToken)
    {
        return _dataFiles.ReadPluginFeed().LiveMap is { } feed
            ? new LivePlayerRead(feed.Players, true, true, feed.Players.Count)
            : await ReadLivePlayersAsync(WindrosePlusTimeout.PageCommandTimeout(), cancellationToken);
    }

    private async Task<LivePlayerRead> ReadLivePlayersAsync(TimeSpan commandTimeout, CancellationToken cancellationToken)
    {
        var fileStatus = _dataFiles.ReadStatus();

        // A game that stopped answering minutes ago is not asked: that would only tie up the WindrosePlus dashboard. What
        // its files last said still counts for as long as it is recent.
        var answersCommands = _dataFiles.ReadHealth() is not { IsStale: true };
        var statusTask = answersCommands
            ? ReadStatusOrNullAsync(cancellationToken)
            : Task.FromResult<WindroseStatus?>(null);
        var livePlayersTask = answersCommands
            ? WindroseLivePlayers.TryReadAsync(_windrose, cancellationToken, commandTimeout)
            : Task.FromResult(new WindroseLivePlayerReadResult(Array.Empty<WindrosePlayer>(), false));
        await Task.WhenAll(statusTask, livePlayersTask);

        var status = await statusTask;
        var liveRead = await livePlayersTask;
        var fallbackStatus = fileStatus is { Players.Count: > 0 } ? fileStatus : status;
        var players = SelectLivePlayers(liveRead, fileStatus, fallbackStatus, _config);
        return new LivePlayerRead(
            players,
            liveRead.Available,
            IsFreshStatusTimestamp(fileStatus?.Timestamp, _config),
            liveRead.ReportedCount);
    }

    public static IReadOnlyList<WindrosePlayer> SelectLivePlayers(
        WindroseLivePlayerReadResult liveRead,
        WindroseStatus? fileStatus,
        WindroseStatus? fallbackStatus,
        WrsmConfig config)
    {
        if (!liveRead.Available)
        {
            return IsFreshStatusTimestamp(fileStatus?.Timestamp, config) && fileStatus is { Players.Count: > 0 }
                ? fileStatus.Players
                : Array.Empty<WindrosePlayer>();
        }

        if (liveRead.Players.Count == 0)
        {
            return Array.Empty<WindrosePlayer>();
        }

        return WindroseLivePlayers.HasFriendlyNames(liveRead.Players)
            ? liveRead.Players
            : WindroseLivePlayers.Merge(fallbackStatus?.Players, liveRead.Players);
    }

    private async Task<WindroseStatus?> ReadStatusOrNullAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await WindrosePlusTimeout.RunAsync(
                _windrose.GetStatusAsync,
                cancellationToken,
                WindrosePlusTimeout.OptionalReadTimeout(_config));
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            return null;
        }
    }

    private static bool IsFreshStatusTimestamp(long? timestamp, WrsmConfig config)
    {
        if (!timestamp.HasValue)
        {
            return false;
        }

        var maxAgeSeconds = Math.Clamp(Math.Max(30, config.LiveMapRelay.MaxAgeSeconds), 30, 300);
        var ageSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp.Value;
        return ageSeconds >= 0 && ageSeconds <= maxAgeSeconds;
    }
}
