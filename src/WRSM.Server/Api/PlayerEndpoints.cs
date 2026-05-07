using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class PlayerEndpoints
{
    private static readonly IReadOnlyDictionary<string, string> InspectCommands =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["position"] = "wp.pos",
            ["health"] = "wp.health",
            ["stamina"] = "wp.stamina",
            ["info"] = "wp.playerinfo"
        };

    private static readonly IReadOnlyDictionary<string, string> AttributeReadCommands =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Health"] = "wp.health",
            ["Stamina"] = "wp.stamina"
        };

    public static void MapPlayerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/players", async (
            HttpContext http,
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

            try
            {
                var knownPlayers = dataFiles.ReadKnownPlayers();
                var fileStatus = dataFiles.ReadStatus();
                var statusTask = ReadStatusOrNullAsync(windrose, config, ct);
                var livePlayersTask = WindroseLivePlayers.TryReadAsync(
                    windrose,
                    ct,
                    WindrosePlusTimeout.OptionalReadTimeout(config));
                await Task.WhenAll(statusTask, livePlayersTask);

                var status = await statusTask;
                var liveRead = await livePlayersTask;
                var fallbackStatus = fileStatus is { Players.Count: > 0 } ? fileStatus : status;
                var livePlayers = SelectLivePlayers(liveRead, fileStatus, fallbackStatus, config);
                if (livePlayers.Count > 0)
                {
                    await dataFiles.RememberPlayersAsync(livePlayers, ct);
                    knownPlayers = dataFiles.ReadKnownPlayers();
                }

                if (livePlayers.Count == 0 && !liveRead.Available)
                {
                    return knownPlayers.Count > 0
                        ? Results.Ok(BuildPlayerRoster(Array.Empty<WindrosePlayer>(), knownPlayers))
                        : WindrosePlusReadFailure.BadGateway();
                }

                return Results.Ok(BuildPlayerRoster(livePlayers, knownPlayers));
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
                var knownPlayers = dataFiles.ReadKnownPlayers();
                return knownPlayers.Count > 0
                    ? Results.Ok(BuildPlayerRoster(Array.Empty<WindrosePlayer>(), knownPlayers))
                    : WindrosePlusReadFailure.BadGateway();
            }
        });

        app.MapPost("/api/v1/players/{name}/inspect", async (
            HttpContext http,
            string name,
            PlayerInspectRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusClient windrose,
            IWindrosePlusDataFiles dataFiles,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            if (!TryValidatePlayerName(name, out var playerName, out var validationError))
            {
                return Results.BadRequest(new { error = validationError });
            }

            if (string.IsNullOrWhiteSpace(request.Kind) ||
                !InspectCommands.TryGetValue(request.Kind.Trim(), out var command))
            {
                return Results.BadRequest(new { error = "Unsupported inspect kind." });
            }

            return Results.Ok(await SendAuditedPlayerCommandAsync(
                windrose,
                audit,
                session.UserName,
                "players.inspect." + request.Kind.Trim().ToLowerInvariant(),
                playerName,
                command,
                [playerName],
                dataFiles,
                ct));
        });

        app.MapPost("/api/v1/players/{name}/speed", async (
            HttpContext http,
            string name,
            PlayerSpeedRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusClient windrose,
            IWindrosePlusDataFiles dataFiles,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            if (!TryValidatePlayerName(name, out var playerName, out var validationError))
            {
                return Results.BadRequest(new { error = validationError });
            }

            if (request.Multiplier < 0 || request.Multiplier > 20)
            {
                return Results.BadRequest(new { error = "Speed multiplier must be between 0 and 20." });
            }

            return Results.Ok(await SendAuditedPlayerCommandAsync(
                windrose,
                audit,
                session.UserName,
                "players.speed",
                playerName,
                "wp.speed",
                [playerName, request.Multiplier.ToString("0.###", CultureInfo.InvariantCulture)],
                dataFiles,
                ct));
        });

        app.MapPost("/api/v1/players/{name}/actions/{action}", async (
            HttpContext http,
            string name,
            string action,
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

            if (!TryValidatePlayerName(name, out var playerName, out var validationError))
            {
                return Results.BadRequest(new { error = validationError });
            }

            if (string.Equals(action, "teleport-to-player", StringComparison.OrdinalIgnoreCase))
            {
                _ = await ReadOptionalJsonAsync<PlayerActionRequest>(http, ct);
            }

            return Results.BadRequest(new { error = "This player action is not available in the installed WindrosePlus/WRSM command set." });
        });

        app.MapPost("/api/v1/players/{name}/attributes/{attribute}/read", async (
            HttpContext http,
            string name,
            string attribute,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusClient windrose,
            IWindrosePlusDataFiles dataFiles,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            if (!TryValidatePlayerName(name, out var playerName, out var playerError))
            {
                return Results.BadRequest(new { error = playerError });
            }

            if (!TryValidateAttributeName(attribute, out var attributeName, out var attributeError))
            {
                return Results.BadRequest(new { error = attributeError });
            }

            if (!AttributeReadCommands.TryGetValue(attributeName, out var command))
            {
                return Results.BadRequest(new { error = "This attribute cannot be read through the installed WindrosePlus command set." });
            }

            return Results.Ok(await SendAuditedPlayerCommandAsync(
                windrose,
                audit,
                session.UserName,
                "players.attributes.read",
                playerName + ":" + attributeName,
                command,
                [playerName],
                dataFiles,
                result => NormalizeAttributeReadResult(attributeName, result),
                ct));
        });

        app.MapPut("/api/v1/players/{name}/attributes/{attribute}", (
            HttpContext http,
            string name,
            string attribute,
            PlayerAttributeSetRequest request,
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

            if (!TryValidatePlayerName(name, out var playerName, out var playerError))
            {
                return Results.BadRequest(new { error = playerError });
            }

            if (!TryValidateAttributeName(attribute, out var attributeName, out var attributeError))
            {
                return Results.BadRequest(new { error = attributeError });
            }

            _ = request.Value.ToString("0.###############", CultureInfo.InvariantCulture);
            return Results.BadRequest(new { error = "Attribute writes are not available in the installed WindrosePlus/WRSM command set." });
        });
    }

    private static async Task<WindroseStatus?> ReadStatusOrNullAsync(
        IWindrosePlusClient windrose,
        WrsmConfig config,
        CancellationToken ct)
    {
        try
        {
            return await WindrosePlusTimeout.RunAsync(
                windrose.GetStatusAsync,
                ct,
                WindrosePlusTimeout.OptionalReadTimeout(config));
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            return null;
        }
    }

    private static IReadOnlyList<WindrosePlayer> BuildPlayerRoster(
        IReadOnlyList<WindrosePlayer> livePlayers,
        IReadOnlyList<WindroseKnownPlayer> knownPlayers)
    {
        var roster = new List<WindrosePlayer>();
        var liveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var player in livePlayers
                     .Where(static player => !string.IsNullOrWhiteSpace(player.Name))
                     .OrderBy(static player => player.Name, StringComparer.OrdinalIgnoreCase))
        {
            liveNames.Add(player.Name);
            roster.Add(player with { Online = true });
        }

        foreach (var known in knownPlayers
                     .Where(static player => !string.IsNullOrWhiteSpace(player.Name))
                     .OrderBy(static player => player.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (liveNames.Contains(known.Name))
            {
                continue;
            }

            roster.Add(new WindrosePlayer(known.Name, false, 0, 0, 0, known.RconName, false));
        }

        return roster;
    }

    private static IReadOnlyList<WindrosePlayer> SelectLivePlayers(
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

    private static async Task<T?> ReadOptionalJsonAsync<T>(HttpContext http, CancellationToken ct)
    {
        if (!http.Request.Body.CanRead)
        {
            return default;
        }

        return await JsonSerializer.DeserializeAsync<T>(
            http.Request.Body,
            new JsonSerializerOptions(JsonSerializerDefaults.Web),
            ct);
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

    private static async Task<RconResult> SendAuditedPlayerCommandAsync(
        IWindrosePlusClient windrose,
        AuditLog audit,
        string admin,
        string action,
        string playerName,
        string command,
        IReadOnlyList<string> args,
        IWindrosePlusDataFiles dataFiles,
        Func<RconResult, RconResult>? normalize,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        RconResult result;
        try
        {
            var commandArgs = TryResolveCachedRconArgs(dataFiles, args) ?? args;
            result = await windrose.SendRconAsync(command, commandArgs, ct);
            if (ShouldRetryWithLiveRconPlayer(result, commandArgs[0]))
            {
                var liveArgs = await TryResolveLiveRconArgsAsync(windrose, args, ct);
                if (liveArgs is not null && !ArgsEqual(liveArgs, commandArgs))
                {
                    result = await windrose.SendRconAsync(command, liveArgs, ct);
                }
                else if (!ArgsEqual(commandArgs, args))
                {
                    result = await windrose.SendRconAsync(command, args, ct);
                }
            }

            if (normalize is not null)
            {
                result = normalize(result);
            }

            result = NormalizePlayerCommandResult(result);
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
                playerName,
                result.Success,
                result.Message,
                watch.ElapsedMilliseconds),
            ct);

        return result;
    }

    private static Task<RconResult> SendAuditedPlayerCommandAsync(
        IWindrosePlusClient windrose,
        AuditLog audit,
        string admin,
        string action,
        string playerName,
        string command,
        IReadOnlyList<string> args,
        IWindrosePlusDataFiles dataFiles,
        CancellationToken ct)
    {
        return SendAuditedPlayerCommandAsync(
            windrose,
            audit,
            admin,
            action,
            playerName,
            command,
            args,
            dataFiles,
            null,
            ct);
    }

    private static RconResult NormalizeAttributeReadResult(string attributeName, RconResult result)
    {
        if (!result.Success)
        {
            return result;
        }

        if (string.Equals(attributeName, "Health", StringComparison.OrdinalIgnoreCase) &&
            result.Message.Contains("UObject:", StringComparison.OrdinalIgnoreCase))
        {
            return new RconResult(
                false,
                "The installed WindrosePlus command set does not expose a numeric Health value for this player.");
        }

        return result;
    }

    private static RconResult NormalizePlayerCommandResult(RconResult result)
    {
        if (!result.Success)
        {
            return result;
        }

        if (result.Message.Contains("Player '", StringComparison.OrdinalIgnoreCase) &&
            result.Message.Contains("' not found", StringComparison.OrdinalIgnoreCase))
        {
            return result with { Success = false };
        }

        return result;
    }

    private static bool ShouldRetryWithLiveRconPlayer(RconResult result, string playerName)
    {
        return !string.IsNullOrWhiteSpace(playerName) &&
            result.Message.Contains("Player '", StringComparison.OrdinalIgnoreCase) &&
            result.Message.Contains("' not found", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string>? TryResolveCachedRconArgs(
        IWindrosePlusDataFiles dataFiles,
        IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return null;
        }

        var cachedPlayers = dataFiles.ReadStatus()?.Players ?? Array.Empty<WindrosePlayer>();
        if (!WindroseLivePlayers.TryResolveRconName(args[0], null, cachedPlayers, out var cachedRconName) ||
            string.Equals(cachedRconName, args[0], StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var cachedArgs = args.ToArray();
        cachedArgs[0] = cachedRconName;
        return cachedArgs;
    }

    private static async Task<IReadOnlyList<string>?> TryResolveLiveRconArgsAsync(
        IWindrosePlusClient windrose,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        if (args.Count == 0)
        {
            return null;
        }

        var livePlayers = await WindroseLivePlayers.ReadAsync(windrose, ct);
        if (WindroseLivePlayers.TryResolveRconName(args[0], null, livePlayers, out var liveRconName) &&
            !string.Equals(liveRconName, args[0], StringComparison.OrdinalIgnoreCase))
        {
            var liveArgs = args.ToArray();
            liveArgs[0] = liveRconName;
            return liveArgs;
        }

        if (livePlayers.Count > 0 && !WindroseLivePlayers.HasFriendlyNames(livePlayers))
        {
            try
            {
                var displayPlayers = (await windrose.GetStatusAsync(ct)).Players;
                if (WindroseLivePlayers.TryResolveRconName(args[0], displayPlayers, livePlayers, out var statusRconName) &&
                    !string.Equals(statusRconName, args[0], StringComparison.OrdinalIgnoreCase))
                {
                    var statusArgs = args.ToArray();
                    statusArgs[0] = statusRconName;
                    return statusArgs;
                }
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
                // Live RCON is the authority; status only helps map friendly
                // display names when wrsm.players is unavailable.
            }
        }

        return null;
    }

    private static bool IsFreshLiveSignal(WindroseLiveMap liveMap, WrsmConfig config)
    {
        if (!liveMap.Timestamp.HasValue)
        {
            return false;
        }

        var maxAgeSeconds = Math.Clamp(config.LiveMapRelay.MaxAgeSeconds, 1, 60);
        var ageSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - liveMap.Timestamp.Value;
        return ageSeconds >= 0 && ageSeconds <= maxAgeSeconds;
    }

    private static bool ArgsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string CreateFailureMessage(Exception exception)
    {
        return string.IsNullOrWhiteSpace(exception.Message)
            ? $"RCON request failed: {exception.GetType().Name}"
            : $"RCON request failed: {exception.Message}";
    }

    private static bool TryValidatePlayerName(string name, out string playerName, out string error)
    {
        playerName = name.Trim();
        error = "";

        if (string.IsNullOrWhiteSpace(playerName))
        {
            error = "Player name is required.";
            return false;
        }

        if (playerName.Any(static character => !IsAllowedPlayerNameCharacter(character)))
        {
            error = "Player name contains unsupported characters.";
            return false;
        }

        return true;
    }

    private static bool IsAllowedPlayerNameCharacter(char value)
    {
        return char.IsLetterOrDigit(value) || value is ' ' or '_' or '-' or '.';
    }

    private static bool TryValidateAttributeName(string attribute, out string attributeName, out string error)
    {
        attributeName = attribute.Trim();
        error = "";

        if (string.IsNullOrWhiteSpace(attributeName))
        {
            error = "Attribute name is required.";
            return false;
        }

        if (attributeName.Any(static character => !char.IsLetterOrDigit(character) && character != '_'))
        {
            error = "Attribute name contains unsupported characters.";
            return false;
        }

        return true;
    }
}

public sealed record PlayerInspectRequest(string Kind);

public sealed record PlayerSpeedRequest(decimal Multiplier);

public sealed record PlayerActionRequest(string? Target);

public sealed record PlayerAttributeSetRequest(decimal Value);
