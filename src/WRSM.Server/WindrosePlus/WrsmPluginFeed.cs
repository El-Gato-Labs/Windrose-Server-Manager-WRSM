namespace WRSM.Server.WindrosePlus;

public enum WrsmPluginFeedState
{
    // No wrsm_live_map.json written by the WRSM plugin (no file, unreadable, or written by an older WRSM relay).
    Absent,

    // The plugin wrote the file but not recently enough to be shown as live.
    Stale,

    Fresh
}

// What the WRSM Lua plugin's own wrsm_live_map.json says about itself. A fresh feed is authoritative, including when
// no entity is in it (an empty server is a valid live state); LiveMap is only populated in that case.
public sealed record WrsmPluginFeed(
    WrsmPluginFeedState State,
    long? Timestamp,
    int IntervalSeconds,
    string? PluginVersion,
    long? MarkersTimestamp = null,
    WindroseLiveMap? LiveMap = null)
{
    // The "source" value the plugin stamps on the files it writes.
    public const string SourceName = "wrsm-plugin";

    public const int DefaultIntervalSeconds = 2;

    // Never judged stale sooner than this: a write interval is a promise, not a deadline, and a game-thread hiccup
    // must not flip the whole map to RCON polling.
    public const int MinFreshWindowSeconds = 15;

    // A feed is never trusted for longer than this, however slowly the plugin says it writes.
    public const int MaxFreshAgeSeconds = 60;

    // How far ahead of this machine's clock a timestamp may be before it is treated as untrustworthy.
    public const int MaxFutureSkewSeconds = 30;

    public static WrsmPluginFeed None { get; } = new(WrsmPluginFeedState.Absent, null, DefaultIntervalSeconds, null);

    public bool IsFresh => State == WrsmPluginFeedState.Fresh;

    // The window a plugin feed stays fresh: at least MinFreshWindowSeconds, the configured live-map age, or three of the plugin's own write intervals
    // when that is longer, never more than MaxFreshAgeSeconds.
    public static int FreshWindowSeconds(int configuredMaxAgeSeconds, int intervalSeconds)
    {
        var interval = intervalSeconds > 0 ? intervalSeconds : DefaultIntervalSeconds;
        var configured = Math.Clamp(configuredMaxAgeSeconds, 1, MaxFreshAgeSeconds);
        return (int)Math.Min(MaxFreshAgeSeconds, Math.Max(MinFreshWindowSeconds, Math.Max(configured, 3L * interval)));
    }

    public static WrsmPluginFeedState Classify(
        long? timestamp,
        int intervalSeconds,
        int configuredMaxAgeSeconds,
        DateTimeOffset now)
    {
        if (!timestamp.HasValue)
        {
            return WrsmPluginFeedState.Stale;
        }

        var ageSeconds = now.ToUnixTimeSeconds() - timestamp.Value;
        if (ageSeconds < -MaxFutureSkewSeconds)
        {
            return WrsmPluginFeedState.Stale;
        }

        return ageSeconds <= FreshWindowSeconds(configuredMaxAgeSeconds, intervalSeconds)
            ? WrsmPluginFeedState.Fresh
            : WrsmPluginFeedState.Stale;
    }
}
