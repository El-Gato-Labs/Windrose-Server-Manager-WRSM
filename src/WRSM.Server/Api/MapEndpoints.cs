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

            await mapGeneration.EnsureSelectedServerMapAsync("wrsm", "map.read", ct);

            try
            {
                var infoTask = ReadMapInfoAsync(windrose, dataFiles, config, ct);
                var liveTask = ReadLiveMapAsync(windrose, dataFiles, companion, staticMapMarkers, config, ct);
                await Task.WhenAll(infoTask, liveTask);
                var info = await infoTask;
                var live = await liveTask;
                var layout = await ReadMapLayoutAsync(windrose, dataFiles, config, info.Info, ct);
                if (!info.Available && !live.Available && !layout.Available)
                {
                    return WindrosePlusReadFailure.BadGateway();
                }

                return Results.Ok(new
                {
                    info = NormalizeMapInfo(info.Info),
                    layout = layout.Layout,
                    live = live.Map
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
                return Results.File(fileTile.Bytes, fileTile.ContentType);
            }

            try
            {
                var tile = await windrose.GetMapTileAsync(z, x, y, ct);
                return tile is null
                    ? Results.NotFound()
                    : Results.File(tile.Bytes, tile.ContentType);
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
                return WindrosePlusReadFailure.BadGateway();
            }
        });
    }

    private sealed record MapInfoRead(WindroseMapInfo Info, bool Available);

    private sealed record LiveMapRead(WindroseLiveMap Map, bool Available);

    private sealed record MapLayoutRead(WindroseMapLayout? Layout, bool Available);

    private sealed record StatusPlayersRead(IReadOnlyList<WindrosePlayer> Players, bool Available);

    private static async Task<MapInfoRead> ReadMapInfoAsync(
        IWindrosePlusClient windrose,
        IWindrosePlusDataFiles dataFiles,
        WrsmConfig config,
        CancellationToken ct)
    {
        if (dataFiles.ReadMapInfo() is { } fileInfo)
        {
            return new MapInfoRead(fileInfo, true);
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

        return new
        {
            ready = info.Ready || hasTileMetadata,
            error = info.Error,
            generation = info.Generation,
            worldMinX = info.WorldMinX,
            worldMaxX = info.WorldMaxX,
            worldMinY = info.WorldMinY,
            worldMaxY = info.WorldMaxY,
            tileSize = info.TileSize,
            maxZoom = info.MaxZoom,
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

    private static async Task<MapLayoutRead> ReadMapLayoutAsync(
        IWindrosePlusClient windrose,
        IWindrosePlusDataFiles dataFiles,
        WrsmConfig config,
        WindroseMapInfo info,
        CancellationToken ct)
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

        var layout = await WindroseWrsmLayout.ReadAsync(windrose, ct, WindrosePlusTimeout.OptionalReadTimeout(config));
        if (layout is { Landmasses.Count: > 0 })
        {
            return new MapLayoutRead(layout, true);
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
        CancellationToken ct)
    {
        var staticPoints = FilterMapPoints(staticMapMarkers.ReadOrImport());
        try
        {
            var companionMap = NormalizeLiveMap(await companion.GetLiveMapAsync(ct));
            var fileMap = dataFiles.ReadLiveMap();
            var hasCompanionMap = HasLiveMapEntities(companionMap);
            var hasFileMap = HasLiveMapEntities(fileMap);
            if (hasCompanionMap)
            {
                if (hasFileMap)
                {
                    return WithStaticMarkers(MergeLiveMaps(companionMap, NormalizeLiveMap(fileMap)), true, staticPoints);
                }

                return WithStaticMarkers(companionMap, true, staticPoints);
            }

            if (hasFileMap)
            {
                return WithStaticMarkers(NormalizeLiveMap(fileMap), true, staticPoints);
            }

            var localMapMetadataAvailable = dataFiles.ReadMapInfo() is not null;
            var liveProbeTimeout = localMapMetadataAvailable
                ? LocalMapLiveProbeTimeout
                : WindrosePlusTimeout.ReadTimeout(config);
            var commandProbeTimeout = localMapMetadataAvailable
                ? LocalMapLiveProbeTimeout
                : WindrosePlusTimeout.OptionalReadTimeout(config);
            var normalizedTask = ReadOptionalLiveMapAsync(windrose, liveProbeTimeout, ct);
            var wrsmMapTask = WindroseWrsmMap.ReadAsync(windrose, ct, commandProbeTimeout);
            await Task.WhenAll(normalizedTask, wrsmMapTask);

            var normalized = await normalizedTask;
            var normalizedMap = normalized.Map;
            var wrsmMap = await wrsmMapTask;
            var hasRconMapData =
                wrsmMap.Players.Count > 0 ||
                wrsmMap.Mobs.Count > 0 ||
                wrsmMap.Resources.Count > 0;
            var hasLiveSignal = normalized.Available || hasRconMapData;
            var players = wrsmMap.Players.Count > 0
                ? wrsmMap.Players
                : normalizedMap.Players;
            var mobs = wrsmMap.Mobs.Count > 0
                ? FilterMapPoints(wrsmMap.Mobs)
                : normalizedMap.Mobs;
            var pointsOfInterest = wrsmMap.Resources.Count > 0
                ? FilterMapPoints(wrsmMap.Resources)
                : normalizedMap.PointsOfInterest;
            if (wrsmMap.Players.Count > 0 || wrsmMap.Mobs.Count > 0 || wrsmMap.Resources.Count > 0)
            {
                return WithStaticMarkers(
                    new WindroseLiveMap(
                        players,
                        mobs,
                        pointsOfInterest,
                        normalizedMap.Timestamp),
                    true,
                    staticPoints);
            }

            var liveRconPlayers = FilterPlayers(await WindroseLivePlayers.ReadAsync(
                windrose,
                ct,
                commandProbeTimeout));
            if (liveRconPlayers.Count > 0)
            {
                if (WindroseLivePlayers.HasFriendlyNames(liveRconPlayers))
                {
                    return WithStaticMarkers(
                        new WindroseLiveMap(
                            liveRconPlayers,
                            mobs,
                            pointsOfInterest,
                            normalizedMap.Timestamp),
                        true,
                        staticPoints);
                }

                var displayPlayers = normalizedMap.Players;
                if (displayPlayers.Count == 0)
                {
                    var statusForMerge = await ReadOptionalStatusPlayersAsync(windrose, liveProbeTimeout, ct);
                    if (statusForMerge.Available)
                    {
                        displayPlayers = statusForMerge.Players;
                    }
                }

                return WithStaticMarkers(
                    new WindroseLiveMap(
                        WindroseLivePlayers.Merge(displayPlayers, liveRconPlayers),
                        mobs,
                        pointsOfInterest,
                        normalizedMap.Timestamp),
                    true,
                    staticPoints);
            }

            if (normalizedMap.Players.Count > 0)
            {
                return WithStaticMarkers(normalized.Map, normalized.Available, staticPoints);
            }

            var statusPlayers = await ReadOptionalStatusPlayersAsync(windrose, liveProbeTimeout, ct);
            if (statusPlayers.Available)
            {
                return WithStaticMarkers(
                    new WindroseLiveMap(
                        statusPlayers.Players,
                        normalizedMap.Mobs,
                        normalizedMap.PointsOfInterest,
                        normalizedMap.Timestamp),
                    true,
                    staticPoints);
            }

            return WithStaticMarkers(normalized.Map, hasLiveSignal, staticPoints);
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            try
            {
                var status = await WindrosePlusTimeout.RunAsync(
                    windrose.GetStatusAsync,
                    ct,
                    WindrosePlusTimeout.ReadTimeout(config));
                return WithStaticMarkers(
                    new WindroseLiveMap(
                        FilterPlayers(status.Players),
                        Array.Empty<WindroseMapPoint>(),
                        Array.Empty<WindroseMapPoint>()),
                    true,
                    staticPoints);
            }
            catch (Exception statusEx) when (
                staticPoints.Count > 0 &&
                WindrosePlusReadFailure.IsDependencyFailure(statusEx))
            {
                return WithStaticMarkers(
                    new WindroseLiveMap(
                        Array.Empty<WindrosePlayer>(),
                        Array.Empty<WindroseMapPoint>(),
                        Array.Empty<WindroseMapPoint>()),
                    true,
                    staticPoints);
            }
        }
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
        IReadOnlyList<WindroseMapPoint> staticPoints)
    {
        if (staticPoints.Count == 0)
        {
            return new LiveMapRead(map, available);
        }

        return new LiveMapRead(
            new WindroseLiveMap(
                map.Players,
                map.Mobs,
                WindroseMapPointMerger.Merge(map.PointsOfInterest, staticPoints),
                map.Timestamp)
            {
                Nodes = map.Nodes
            },
            true);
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

