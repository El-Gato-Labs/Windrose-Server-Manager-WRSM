using System.Diagnostics;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class MapEndpoints
{
    private static readonly TimeSpan LocalMapLiveProbeTimeout = TimeSpan.FromMilliseconds(150);

    public static void MapMapEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/map", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusDataFiles dataFiles,
            IWindroseMapGenerationCoordinator mapGeneration,
            IWindroseCompanionLiveMapClient companion,
            IWindroseStaticMapMarkerImporter staticMapMarkers,
            IWindrosePlusClient windrose,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            // Read once and shared by everything below, so one request sees one answer. While the plugin feed is fresh the
            // map is served from files alone: WindrosePlus is not asked for metadata or live data. The one-off tile
            // generation trigger still runs, behind the coordinator's throttle (once per window, 60 s before a failure is
            // retried, never concurrently), so a new install gets its tiles.
            var pluginFeed = dataFiles.ReadPluginFeed();
            await mapGeneration.EnsureSelectedServerMapAsync("wrsm", "map.read", ct);

            try
            {
                var infoTask = ReadMapInfoAsync(windrose, dataFiles, config, pluginFeed, ct);
                var liveTask = ReadLiveMapAsync(windrose, dataFiles, companion, staticMapMarkers, config, pluginFeed, ct);
                await Task.WhenAll(infoTask, liveTask);
                var info = await infoTask;
                var live = await liveTask;
                var layout = ReadMapLayout(dataFiles, info.Info);
                if (!info.Available && !live.Available && !layout.Available)
                {
                    return WindrosePlusReadFailure.BadGateway();
                }

                return Results.Ok(new
                {
                    info = NormalizeMapInfo(info.Info),
                    layout = layout.Layout,
                    live = LiveResponse(live)
                });
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
                return WindrosePlusReadFailure.BadGateway();
            }
        });

        app.MapPost("/api/v1/map/generate", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusClient windrose,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            return Results.Ok(await SendAuditedMapCommandAsync(
                windrose,
                audit,
                session.UserName,
                "map.generate",
                "wp.mapgen",
                ct));
        });

        app.MapPost("/api/v1/map/export", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusClient windrose,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            return Results.Ok(await SendAuditedMapCommandAsync(
                windrose,
                audit,
                session.UserName,
                "map.export",
                "wp.mapexport",
                ct));
        });

        app.MapGet("/api/v1/map/tiles/{z:int}/{x:int}-{y:int}.png", async (
            HttpContext http,
            int z,
            int x,
            int y,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusDataFiles dataFiles,
            IWindrosePlusClient windrose,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            if (z < 0 || x < 0 || y < 0)
            {
                return Results.BadRequest(new { error = "Tile coordinates must be non-negative." });
            }

            http.Response.Headers.CacheControl = "no-store, max-age=0";
            http.Response.Headers.Pragma = "no-cache";
            http.Response.Headers.Expires = "0";

            if (dataFiles.ReadMapTile(z, x, y) is { } fileTile)
            {
                return TileImageResult(http, fileTile.Bytes);
            }

            try
            {
                var tile = await windrose.GetMapTileAsync(z, x, y, ct);
                return tile is null
                    ? Results.NotFound()
                    : TileImageResult(http, tile.Bytes);
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
                return WindrosePlusReadFailure.BadGateway();
            }
        });
    }

    private const string InvalidTileMessage = "Map tile was not a valid image.";
    private const string TileContentType = "image/png";

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // The tile bytes come from WindrosePlus (or its data files), which WRSM does not control, so neither the
    // upstream Content-Type nor the payload is trusted. Only a PNG is served, always with the fixed PNG
    // content type, so a response can never be interpreted as HTML or script by the browser.
    private static IResult TileImageResult(HttpContext http, byte[] bytes)
    {
        if (!IsPng(bytes))
        {
            return Results.Json(new { error = InvalidTileMessage }, statusCode: StatusCodes.Status502BadGateway);
        }

        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(bytes, TileContentType);
    }

    // The 8-byte signature followed by the mandatory IHDR chunk header (length 13, type "IHDR").
    private static bool IsPng(ReadOnlySpan<byte> bytes)
    {
        const int signatureLength = 8;
        const int firstChunkHeaderLength = 8;
        if (bytes.Length < signatureLength + firstChunkHeaderLength || !bytes[..signatureLength].SequenceEqual(PngSignature))
        {
            return false;
        }

        ReadOnlySpan<byte> ihdrChunkHeader = [0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
        return bytes.Slice(signatureLength, firstChunkHeaderLength).SequenceEqual(ihdrChunkHeader);
    }

    private sealed record MapInfoRead(WindroseMapInfo Info, bool Available);

    // Where the live data came from: "plugin" (the WRSM plugin's own feed, fresh), "companion", "files" (the relay's
    // snapshot or WindrosePlus data files), "api" (WindrosePlus HTTP livemap or status) or "none". The map endpoint
    // never sends RCON commands; wrsm.map and wrsm.layout belong to the relay service.
    private sealed record LiveMapRead(
        WindroseLiveMap Map,
        bool Available,
        string Source = LiveSource.None,
        WrsmPluginFeed? Plugin = null);

    private static class LiveSource
    {
        public const string Plugin = "plugin";
        public const string Companion = "companion";
        public const string Files = "files";
        public const string Api = "api";
        public const string None = "none";
    }

    private static object LiveResponse(LiveMapRead live)
    {
        return new
        {
            players = live.Map.Players,
            mobs = live.Map.Mobs,
            pointsOfInterest = live.Map.PointsOfInterest,
            nodes = live.Map.Nodes,
            timestamp = live.Map.Timestamp,
            source = live.Source,
            intervalSeconds = live.Plugin?.IntervalSeconds,
            pluginVersion = live.Plugin?.PluginVersion
        };
    }

    private sealed record MapLayoutRead(WindroseMapLayout? Layout, bool Available);

    private sealed record StatusPlayersRead(IReadOnlyList<WindrosePlayer> Players, bool Available);

    private static async Task<MapInfoRead> ReadMapInfoAsync(
        IWindrosePlusClient windrose,
        IWindrosePlusDataFiles dataFiles,
        WrsmConfig config,
        WrsmPluginFeed pluginFeed,
        CancellationToken ct)
    {
        if (dataFiles.ReadMapInfo() is { } fileInfo)
        {
            return new MapInfoRead(fileInfo, true);
        }

        if (pluginFeed.IsFresh)
        {
            return new MapInfoRead(new WindroseMapInfo(false, "Map tiles have not been generated yet.", null), false);
        }

        try
        {
            var info = await WindrosePlusTimeout.RunAsync(
                windrose.GetMapInfoAsync,
                ct,
                WindrosePlusTimeout.ReadTimeout(config)) ?? new WindroseMapInfo(false, null, null);
            return new MapInfoRead(info, true);
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            var message = string.IsNullOrWhiteSpace(ex.Message)
                ? "Map metadata unavailable."
                : "Map metadata unavailable: " + ex.Message;
            return new MapInfoRead(new WindroseMapInfo(false, message, null), false);
        }
    }

    private static object NormalizeMapInfo(WindroseMapInfo info)
    {
        var hasTileMetadata =
            info.WorldMinX.HasValue &&
            info.WorldMaxX.HasValue &&
            info.WorldMinY.HasValue &&
            info.WorldMaxY.HasValue &&
            info.MaxZoom.HasValue;

        // Unknown orientation: report the map as not ready with an error and echo the raw value so the client refuses to
        // draw markers on tiles whose layout it cannot place them on.
        var orientation = WindroseMapOrientation.Resolve(info.Orientation, out var orientationError) ?? info.Orientation;

        return new
        {
            ready = orientationError is null && (info.Ready || hasTileMetadata),
            error = info.Error ?? orientationError,
            generation = info.Generation,
            worldMinX = info.WorldMinX,
            worldMaxX = info.WorldMaxX,
            worldMinY = info.WorldMinY,
            worldMaxY = info.WorldMaxY,
            tileSize = info.TileSize,
            maxZoom = info.MaxZoom,
            orientation,
            islandBounds = info.IslandBounds is null
                ? null
                : new
                {
                    minX = info.IslandBounds.MinX,
                    maxX = info.IslandBounds.MaxX,
                    minY = info.IslandBounds.MinY,
                    maxY = info.IslandBounds.MaxY
                }
        };
    }

    // Layouts come from files only. The relay (or the plugin itself) keeps wrsm_world_layout.json current; the endpoint
    // never asks over RCON.
    private static MapLayoutRead ReadMapLayout(IWindrosePlusDataFiles dataFiles, WindroseMapInfo info)
    {
        if (HasTileMetadata(info))
        {
            return new MapLayoutRead(null, true);
        }

        var terrainLayout = dataFiles.ReadGeneratedTerrainLayout();
        if (terrainLayout is { Landmasses.Count: > 0 })
        {
            return new MapLayoutRead(terrainLayout, true);
        }

        if (dataFiles.ReadMapLayout() is { Landmasses.Count: > 0 } fileLayout)
        {
            return new MapLayoutRead(fileLayout, true);
        }

        return new MapLayoutRead(null, false);
    }

    private static bool HasTileMetadata(WindroseMapInfo info)
    {
        return info.WorldMinX.HasValue &&
               info.WorldMaxX.HasValue &&
               info.WorldMinY.HasValue &&
               info.WorldMaxY.HasValue &&
               info.MaxZoom.HasValue;
    }

    private static async Task<LiveMapRead> ReadLiveMapAsync(
        IWindrosePlusClient windrose,
        IWindrosePlusDataFiles dataFiles,
        IWindroseCompanionLiveMapClient companion,
        IWindroseStaticMapMarkerImporter staticMapMarkers,
        WrsmConfig config,
        WrsmPluginFeed pluginFeed,
        CancellationToken ct)
    {
        var staticPoints = FilterMapPoints(staticMapMarkers.ReadOrImport());

        // A fresh plugin feed is authoritative, even when nobody is online: nothing else is asked.
        if (pluginFeed is { IsFresh: true, LiveMap: { } pluginMap })
        {
            return WithStaticMarkers(NormalizeLiveMap(pluginMap), true, staticPoints, LiveSource.Plugin, pluginFeed);
        }

        WindroseLiveMap companionMap;
        try
        {
            companionMap = NormalizeLiveMap(await companion.GetLiveMapAsync(ct));
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            companionMap = NormalizeLiveMap(null);
        }

        var fileMap = dataFiles.ReadLiveMap();
        var hasCompanionMap = HasLiveMapEntities(companionMap);
        var hasFileMap = HasLiveMapEntities(fileMap);
        if (hasCompanionMap)
        {
            return WithStaticMarkers(
                hasFileMap ? MergeLiveMaps(companionMap, NormalizeLiveMap(fileMap)) : companionMap,
                true,
                staticPoints,
                LiveSource.Companion);
        }

        // The relay's snapshot is the answer to the last wrsm.map it sent, empty or not.
        if (dataFiles.ReadFreshRelayLiveMap() is { } relayMap)
        {
            return WithStaticMarkers(NormalizeLiveMap(relayMap), true, staticPoints, LiveSource.Files);
        }

        if (hasFileMap)
        {
            return WithStaticMarkers(NormalizeLiveMap(fileMap), true, staticPoints, LiveSource.Files);
        }

        // Neither the plugin nor the relay has anything current. WindrosePlus is asked over HTTP, at most once per relay
        // interval no matter how many clients are polling.
        var localMapMetadataAvailable = dataFiles.ReadMapInfo() is not null;
        var probeTimeout = localMapMetadataAvailable
            ? LocalMapLiveProbeTimeout
            : WindrosePlusTimeout.ReadTimeout(config);
        var probeInterval = TimeSpan.FromMilliseconds(Math.Clamp(config.LiveMapRelay.IntervalMilliseconds, 250, 10_000));
        var probe = await WindroseLiveProbeGate.For(windrose)
            .GetAsync(probeInterval, () => ProbeWindrosePlusLiveAsync(windrose, probeTimeout))
            .WaitAsync(ct);

        if (probe.Map.Players.Count > 0)
        {
            return WithStaticMarkers(probe.Map, probe.MapAvailable, staticPoints, LiveSource.Api);
        }

        if (probe.StatusPlayers is { } statusPlayers)
        {
            return WithStaticMarkers(
                new WindroseLiveMap(
                    statusPlayers,
                    probe.Map.Mobs,
                    probe.Map.PointsOfInterest,
                    probe.Map.Timestamp),
                true,
                staticPoints,
                LiveSource.Api);
        }

        return WithStaticMarkers(
            probe.Map,
            probe.MapAvailable,
            staticPoints,
            probe.MapAvailable ? LiveSource.Api : LiveSource.None);
    }

    // Shared between concurrent requests, so it runs on its own timeouts and not on any one request's cancellation.
    private static async Task<WindroseLiveProbe> ProbeWindrosePlusLiveAsync(IWindrosePlusClient windrose, TimeSpan timeout)
    {
        var live = await ReadOptionalLiveMapAsync(windrose, timeout, CancellationToken.None);
        if (live.Map.Players.Count > 0)
        {
            return new WindroseLiveProbe(live.Map, live.Available, null);
        }

        var status = await ReadOptionalStatusPlayersAsync(windrose, timeout, CancellationToken.None);
        return new WindroseLiveProbe(live.Map, live.Available, status.Available ? status.Players : null);
    }

    private static async Task<LiveMapRead> ReadOptionalLiveMapAsync(
        IWindrosePlusClient windrose,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            var live = await WindrosePlusTimeout.RunAsync(
                    windrose.GetLiveMapAsync,
                    ct,
                    timeout);
            return new LiveMapRead(NormalizeLiveMap(live), true);
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            return new LiveMapRead(new WindroseLiveMap(Array.Empty<WindrosePlayer>()), false);
        }
    }

    private static async Task<StatusPlayersRead> ReadOptionalStatusPlayersAsync(
        IWindrosePlusClient windrose,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            var status = await WindrosePlusTimeout.RunAsync(
                windrose.GetStatusAsync,
                ct,
                timeout);
            return new StatusPlayersRead(FilterPlayers(status.Players), true);
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            return new StatusPlayersRead(Array.Empty<WindrosePlayer>(), false);
        }
    }

    private static WindroseLiveMap NormalizeLiveMap(WindroseLiveMap? live)
    {
        return new WindroseLiveMap(
            FilterPlayers(live?.Players),
            FilterMapPoints(live?.Mobs),
            FilterMapPoints(WindroseMapPointMerger.Merge(live?.PointsOfInterest, live?.Nodes)),
            live?.Timestamp);
    }

    private static WindroseLiveMap MergeLiveMaps(WindroseLiveMap primary, WindroseLiveMap secondary)
    {
        return new WindroseLiveMap(
            primary.Players.Count > 0 ? primary.Players : secondary.Players,
            WindroseMapPointMerger.Merge(primary.Mobs, secondary.Mobs),
            WindroseMapPointMerger.Merge(primary.PointsOfInterest, secondary.PointsOfInterest),
            primary.Timestamp ?? secondary.Timestamp);
    }

    private static LiveMapRead WithStaticMarkers(
        WindroseLiveMap map,
        bool available,
        IReadOnlyList<WindroseMapPoint> staticPoints,
        string source,
        WrsmPluginFeed? plugin = null)
    {
        if (staticPoints.Count == 0)
        {
            return new LiveMapRead(map, available, source, plugin);
        }

        return new LiveMapRead(
            new WindroseLiveMap(
                map.Players,
                map.Mobs,
                WindroseMapPointMerger.Merge(
                    map.PointsOfInterest.Where(point => !IsSavedFastTravel(point, staticPoints)).ToArray(),
                    staticPoints),
                map.Timestamp)
            {
                Nodes = map.Nodes
            },
            true,
            source,
            plugin);
    }

    // The live feed and the save both report a bell, a little apart. The saved one is used: its name does not depend on
    // which bells happen to be loaded.
    private static bool IsSavedFastTravel(WindroseMapPoint point, IReadOnlyList<WindroseMapPoint> staticPoints)
    {
        const double sameBellDistance = 500;
        return IsFastTravel(point.Kind) &&
               staticPoints.Any(saved =>
                   IsFastTravel(saved.Kind) &&
                   Math.Abs(saved.X - point.X) <= sameBellDistance &&
                   Math.Abs(saved.Y - point.Y) <= sameBellDistance);
    }

    private static bool HasLiveMapEntities(WindroseLiveMap? live)
    {
        return live is not null &&
               (live.Players.Count > 0 ||
                live.Mobs.Count > 0 ||
                live.PointsOfInterest.Count > 0 ||
                live.Nodes.Count > 0);
    }

    private static IReadOnlyList<WindrosePlayer> EnrichLiveMapPlayers(
        IReadOnlyList<WindrosePlayer> liveMapPlayers,
        IReadOnlyList<WindrosePlayer> displayPlayers)
    {
        return displayPlayers.Count > 0
            ? WindroseLivePlayers.Merge(displayPlayers, liveMapPlayers)
            : liveMapPlayers;
    }

    private static IReadOnlyList<WindrosePlayer> FilterPlayers(IReadOnlyList<WindrosePlayer>? players)
    {
        return players?
            .Where(player => HasUsableWorldCoordinates(player.X, player.Y))
            .ToArray()
            ?? Array.Empty<WindrosePlayer>();
    }

    private static IReadOnlyList<WindroseMapPoint> FilterMapPoints(IReadOnlyList<WindroseMapPoint>? points)
    {
        var filtered = points?
            .Where(point => HasUsableWorldCoordinates(point.X, point.Y))
            .ToArray()
            ?? Array.Empty<WindroseMapPoint>();
        return NormalizeMapPoints(filtered);
    }

    private static IReadOnlyList<WindroseMapPoint> NormalizeMapPoints(IReadOnlyList<WindroseMapPoint> points)
    {
        if (points.Count == 0)
        {
            return points;
        }

        var normalized = new List<WindroseMapPoint>(points.Count);
        var factionTownIndex = 0;
        foreach (var point in points)
        {
            var kind = point.Kind.Trim();
            var name = point.Name.Trim();
            var normalizedName = NormalizeMapPointToken(name);
            if (IsClassSuffixArtifact(kind, normalizedName))
            {
                continue;
            }

            if (IsFastTravel(kind))
            {
                if (normalizedName == "02" || normalizedName == "fasttravelbell")
                {
                    name = "Fast Travel Bell";
                }
                else if (normalizedName == "03" || normalizedName == "factiontown")
                {
                    factionTownIndex++;
                    name = $"Faction Town {factionTownIndex}";
                }
            }

            normalized.Add(point with { Kind = kind, Name = name });
        }

        return normalized;
    }

    private static bool IsFastTravel(string kind)
    {
        return string.Equals(kind, "fast-travel", StringComparison.OrdinalIgnoreCase) ||
               kind.Contains("fasttravel", StringComparison.OrdinalIgnoreCase) ||
               kind.Contains("travel", StringComparison.OrdinalIgnoreCase) ||
               kind.Contains("bell", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClassSuffixArtifact(string kind, string normalizedName)
    {
        return normalizedName == "c" &&
            (IsFastTravel(kind) ||
             string.Equals(kind, "ship", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeMapPointToken(string value)
    {
        Span<char> buffer = stackalloc char[value.Length];
        var index = 0;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c) || c is '-' or '_')
            {
                continue;
            }

            buffer[index] = char.ToLowerInvariant(c);
            index++;
        }

        return new string(buffer[..index]);
    }

    private static bool HasUsableWorldCoordinates(double x, double y)
    {
        return double.IsFinite(x) &&
               double.IsFinite(y) &&
               (Math.Abs(x) >= 100 || Math.Abs(y) >= 100);
    }

    private static IResult? RequireWrite(
        HttpContext http,
        WrsmConfig config,
        SessionStore sessions,
        CsrfService csrf,
        out Session session)
    {
        if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out var token, out session))
        {
            return Results.Unauthorized();
        }

        if (!http.Request.Headers.TryGetValue("X-WRSM-CSRF", out var csrfToken) ||
            !csrf.Validate(token, csrfToken.ToString()))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return null;
    }

    private static async Task<RconResult> SendAuditedMapCommandAsync(
        IWindrosePlusClient windrose,
        AuditLog audit,
        string admin,
        string action,
        string command,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        RconResult result;
        try
        {
            result = await windrose.SendRconAsync(command, ct);
        }
        catch (Exception ex)
        {
            result = new RconResult(false, CreateFailureMessage(ex));
        }
        finally
        {
            watch.Stop();
        }

        await audit.AppendAsync(
            new AuditEntry(
                DateTimeOffset.UtcNow,
                admin,
                action,
                "map",
                result.Success,
                result.Message,
                watch.ElapsedMilliseconds),
            ct);

        return result;
    }

    private static string CreateFailureMessage(Exception exception)
    {
        return string.IsNullOrWhiteSpace(exception.Message)
            ? $"RCON request failed: {exception.GetType().Name}"
            : $"RCON request failed: {exception.Message}";
    }
}

