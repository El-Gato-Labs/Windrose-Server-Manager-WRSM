using System.Text.Json.Serialization;

namespace WRSM.Server.WindrosePlus;

// LastHeartbeat and Reason are only set for health read from WindrosePlus data files: Status is "stale" when the
// last heartbeat is too old to trust, and Reason says why a status other than the file's own was reported.
public sealed record WindrosePlusHealth(
    string Status,
    string Version,
    DateTimeOffset? LastHeartbeat = null,
    string? Reason = null)
{
    public const string StaleStatus = "stale";

    [JsonIgnore]
    public bool IsStale => string.Equals(Status, StaleStatus, StringComparison.OrdinalIgnoreCase);
}
public sealed record WindrosePlayer(string Name, bool Alive, double X, double Y, double Z, string? RconName = null, bool Online = true);
public sealed record WindroseKnownPlayer(string Name, string? RconName = null, DateTimeOffset? LastSeenAt = null);
public sealed record WindroseStatus(
    string ServerName,
    string WindrosePlusVersion,
    IReadOnlyList<WindrosePlayer> Players,
    IReadOnlyDictionary<string, decimal> Multipliers,
    long? Timestamp = null);
public sealed record RconResult(bool Success, string Message);
public sealed record WindroseCommand(string Name, string Usage, string Description, string Category);
public sealed record WindroseRconLogEntry(string Command, string Status, string Message, DateTimeOffset? Timestamp);
public sealed record WindrosePakStatus(
    [property: JsonPropertyName("wrapper_present")] bool WrapperPresent,
    [property: JsonPropertyName("multipliers_pak_present")] bool MultipliersPakPresent,
    [property: JsonPropertyName("curvetables_pak_present")] bool CurvetablesPakPresent,
    bool Stale,
    [property: JsonPropertyName("stale_reason")] string? StaleReason);
public sealed record WindroseIslandBounds(
    [property: JsonPropertyName("min_x")] double? MinX,
    [property: JsonPropertyName("max_x")] double? MaxX,
    [property: JsonPropertyName("min_y")] double? MinY,
    [property: JsonPropertyName("max_y")] double? MaxY);
public sealed record WindroseMapInfo(
    bool Ready,
    string? Error,
    object? Generation,
    [property: JsonPropertyName("world_min_x")] double? WorldMinX = null,
    [property: JsonPropertyName("world_max_x")] double? WorldMaxX = null,
    [property: JsonPropertyName("world_min_y")] double? WorldMinY = null,
    [property: JsonPropertyName("world_max_y")] double? WorldMaxY = null,
    [property: JsonPropertyName("tile_size")] int? TileSize = null,
    [property: JsonPropertyName("max_zoom")] int? MaxZoom = null,
    [property: JsonPropertyName("island_bounds")] WindroseIslandBounds? IslandBounds = null,
    [property: JsonPropertyName("orientation")] string? Orientation = null);
public sealed record WindroseMapPoint(string Name, string Kind, double X, double Y, double Z);
public sealed record WindroseMapLandmass(
    string Name,
    string Kind,
    double X,
    double Y,
    double Width,
    double Height,
    double Rotation = 0);
public sealed record WindroseMapLayout(
    string Source,
    DateTimeOffset? GeneratedAt,
    IReadOnlyList<WindroseMapLandmass> Landmasses);
public sealed record WindroseMapTile(byte[] Bytes, string ContentType);
public sealed class WindroseLiveMap
{
    public WindroseLiveMap()
    {
    }

    public WindroseLiveMap(
        IReadOnlyList<WindrosePlayer>? players,
        IReadOnlyList<WindroseMapPoint>? mobs = null,
        IReadOnlyList<WindroseMapPoint>? pointsOfInterest = null,
        long? timestamp = null)
    {
        Players = players ?? Array.Empty<WindrosePlayer>();
        Mobs = mobs ?? Array.Empty<WindroseMapPoint>();
        PointsOfInterest = pointsOfInterest ?? Array.Empty<WindroseMapPoint>();
        Timestamp = timestamp;
    }

    public IReadOnlyList<WindrosePlayer> Players { get; init; } = Array.Empty<WindrosePlayer>();
    public IReadOnlyList<WindroseMapPoint> Mobs { get; init; } = Array.Empty<WindroseMapPoint>();
    public IReadOnlyList<WindroseMapPoint> PointsOfInterest { get; init; } = Array.Empty<WindroseMapPoint>();
    [JsonPropertyName("nodes")]
    public IReadOnlyList<WindroseMapPoint> Nodes { get; init; } = Array.Empty<WindroseMapPoint>();
    [JsonPropertyName("timestamp")]
    public long? Timestamp { get; init; }
}
public sealed record WindroseConfigSnapshot(IReadOnlyDictionary<string, object> Values);
