using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WRSM.Server.Audit;
using WRSM.Server.Backups;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class WorldEndpoints
{
    // Stands in for the server join password in GET responses; saving it back keeps the password on disk.
    public const string RedactedPasswordPlaceholder = "********";

    private const string ServerDescriptionId = "server-description";
    private const string WorldDescriptionId = "world-description";
    internal const string ServerChangedMessage = "The selected server changed. Reload this page before saving.";
    private const string FileChangedMessage = "The file changed since you opened it. Reload before saving.";
    private const string NoGameDirectoryMessage = "No game directory is configured for the selected server.";
    private const string WorldDescriptionUnavailableMessage = "WorldDescription.json is not available for the selected server.";
    private const string UnknownConfigFileMessage = "Config file is not available for the selected server.";

    private static readonly IReadOnlyList<MultiplierMetadata> MultiplierKeys =
    [
        new("xp", true, false),
        new("loot", false, false),
        new("stack_size", true, false),
        new("inventory_size", true, false),
        new("weight", true, false),
        new("craft_efficiency", false, false),
        new("crop_speed", false, false),
        new("cooking_speed", false, false),
        new("harvest_yield", false, false),
        new("points_per_level", true, true)
    ];

    public static void MapWorldEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/world/settings", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            var resolution = ResolveConfigFile(config.Operations.GameDirectory, WorldDescriptionId);
            if (resolution.File is not { } file)
            {
                return Results.Ok(WorldSettingsResponse.Unavailable(resolution.Error ?? WorldDescriptionUnavailableMessage));
            }

            return Results.Ok(ReadWorldSettings(file));
        });

        app.MapPut("/api/v1/world/settings", async (
            HttpContext http,
            WorldSettingsUpdateRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            AuditLog audit,
            IServerProcessManager processes,
            ServerOperationStore operations,
            RestoreRecoveryService recovery,
            ConfigFileBackupStore backups,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            // The slot comes first. Everything below resolves, checks, reads and writes under the lease, and the slot is
            // what keeps the selected server from being switched halfway, so all of it works on one snapshot of that server.
            using var lease = await ConfigWriteGuard.AcquireAsync(
                processes,
                operations,
                recovery,
                ConfigWriteGuard.StopBeforeConfigChangeMessage("world settings"),
                session.UserName,
                ct);
            if (lease.Refusal is not null)
            {
                return lease.Refusal;
            }

            var server = SelectedServer.Capture(config);
            var resolution = ResolveConfigFile(server.GameDirectory, WorldDescriptionId);
            if (resolution.File is not { } file)
            {
                var unavailable = resolution.Error ?? WorldDescriptionUnavailableMessage;
                lease.Fail(unavailable);
                return Results.NotFound(new { error = unavailable });
            }

            if (!MatchesExpectedPath(request.ExpectedPath, file.Path))
            {
                lease.Fail(ServerChangedMessage);
                return Results.Conflict(new { error = ServerChangedMessage });
            }

            var existing = ReadConfigObject(file.Path, file.Name);
            if (!existing.Exists)
            {
                return Results.NotFound(new { error = WorldDescriptionUnavailableMessage });
            }

            if (VersionMismatch(request.ExpectedVersion, existing.Version))
            {
                return Results.Conflict(new { error = FileChangedMessage });
            }

            if (existing.Content is not { } root)
            {
                return Results.Conflict(new { error = "WorldDescription.json could not be read; fix or restore it before saving." });
            }

            if (GetWorldSettings(root) is not { } worldSettings)
            {
                return Results.Conflict(new { error = "WorldDescription.json has no WorldSettings section; nothing was changed." });
            }

            if (ApplyWorldSettingUpdates(worldSettings, request) is { } error)
            {
                return Results.BadRequest(new { error });
            }

            var saveFailure = await SaveConfigFileAsync(
                backups,
                server.ServerId,
                file,
                root,
                "World settings could not be saved.",
                ct);
            if (saveFailure is not null)
            {
                lease.Fail("World settings could not be saved.");
                return saveFailure;
            }

            await audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    session.UserName,
                    "world.settings.update",
                    "WorldDescription.json",
                    true,
                    "saved",
                    0),
                ct);

            return Results.Ok(ReadWorldSettings(file));
        });

        app.MapGet("/api/v1/world/config", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(ReadConfigFiles(config));
        });

        app.MapPut("/api/v1/world/config/{id}", async (
            HttpContext http,
            string id,
            WorldConfigUpdateRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            AuditLog audit,
            IServerProcessManager processes,
            ServerOperationStore operations,
            RestoreRecoveryService recovery,
            ConfigFileBackupStore backups,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            if (id is not (ServerDescriptionId or WorldDescriptionId))
            {
                return Results.NotFound(new { error = UnknownConfigFileMessage });
            }

            if (request.Content.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                return Results.BadRequest(new { error = "Config content is required." });
            }

            if (request.Content.ValueKind != JsonValueKind.Object)
            {
                return Results.BadRequest(new { error = "Config content must be a JSON object." });
            }

            JsonNode? content;
            try
            {
                content = JsonNode.Parse(request.Content.GetRawText());
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Config content is not valid JSON." });
            }

            if (content is not JsonObject contentObject)
            {
                return Results.BadRequest(new { error = "Config content must be a JSON object." });
            }

            // The slot comes first. Everything below resolves, checks, reads and writes under the lease, and the slot is
            // what keeps the selected server from being switched halfway, so all of it works on one snapshot of that server.
            using var lease = await ConfigWriteGuard.AcquireAsync(
                processes,
                operations,
                recovery,
                ConfigWriteGuard.StopBeforeConfigChangeMessage(
                    id == ServerDescriptionId ? "the server configuration" : "the world configuration"),
                session.UserName,
                ct);
            if (lease.Refusal is not null)
            {
                return lease.Refusal;
            }

            var server = SelectedServer.Capture(config);
            var resolution = ResolveConfigFile(server.GameDirectory, id);
            if (resolution.File is not { } file)
            {
                var unavailable = resolution.Error ?? UnknownConfigFileMessage;
                lease.Fail(unavailable);
                return Results.NotFound(new { error = unavailable });
            }

            if (!MatchesExpectedPath(request.ExpectedPath, file.Path))
            {
                lease.Fail(ServerChangedMessage);
                return Results.Conflict(new { error = ServerChangedMessage });
            }

            // The editor only ever shows a file that exists; creating one from a client document would write a
            // file the game never produced.
            var existing = ReadConfigObject(file.Path, file.Name);
            if (!existing.Exists)
            {
                return Results.NotFound(new
                {
                    error = $"{file.Name} does not exist yet. Start the server once so the game creates it."
                });
            }

            if (VersionMismatch(request.ExpectedVersion, existing.Version))
            {
                return Results.Conflict(new { error = FileChangedMessage });
            }

            if (file.Id == ServerDescriptionId &&
                !request.Force &&
                CheckWorldIslandId(server.GameDirectory, existing.Content, contentObject) is { } worldIdFailure)
            {
                return worldIdFailure;
            }

            if (file.Id == ServerDescriptionId && RestoreRedactedPassword(contentObject, existing) is { } passwordFailure)
            {
                return passwordFailure;
            }

            var saveFailure = await SaveConfigFileAsync(
                backups,
                server.ServerId,
                file,
                contentObject,
                "Config file could not be saved.",
                ct);
            if (saveFailure is not null)
            {
                lease.Fail("Config file could not be saved.");
                return saveFailure;
            }

            await audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    session.UserName,
                    "world.config.update",
                    file.Id,
                    true,
                    "saved",
                    0),
                ct);

            return Results.Ok(ReadConfigFile(file));
        });

        app.MapGet("/api/v1/world/pak-status", async (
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

            if (dataFiles.ReadHealth() is { IsStale: false })
            {
                return Results.Ok(new WindrosePakStatus(true, false, false, false, null));
            }

            try
            {
                return Results.Ok(await WindrosePlusTimeout.RunAsync(
                    windrose.GetPakStatusAsync,
                    ct,
                    WindrosePlusTimeout.ReadTimeout(config)));
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
                return WindrosePlusReadFailure.BadGateway();
            }
        });

        app.MapGet("/api/v1/world/multipliers", async (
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

            if (dataFiles.ReadStatus() is { } snapshot)
            {
                return Results.Ok(CreateMultiplierResponse(snapshot.Multipliers));
            }

            try
            {
                var status = await WindrosePlusTimeout.RunAsync(
                    windrose.GetStatusAsync,
                    ct,
                    WindrosePlusTimeout.ReadTimeout(config));
                return Results.Ok(CreateMultiplierResponse(status.Multipliers));
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
                return WindrosePlusReadFailure.BadGateway();
            }
        });

        app.MapPut("/api/v1/world/multipliers", (
            HttpContext http,
            MultiplierUpdateRequest request,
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

            return UnsupportedWorldMutation();
        });

        app.MapPost("/api/v1/world/presets/{name}/apply", (
            HttpContext http,
            string name,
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

            return UnsupportedWorldMutation();
        });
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

    private static IResult UnsupportedWorldMutation()
    {
        return Results.Json(
            new { error = "World multiplier writes are not supported by the installed Windrose command set." },
            statusCode: StatusCodes.Status501NotImplemented);
    }

    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true
    };

    private static WorldConfigResponse ReadConfigFiles(WrsmConfig config)
    {
        var files = new List<ResolvedWorldConfigFile>();
        var gameDirectory = config.Operations.GameDirectory;
        var serverDescription = ResolveConfigFile(gameDirectory, ServerDescriptionId);
        if (serverDescription.File is not { } serverFile)
        {
            return new WorldConfigResponse([], serverDescription.Error);
        }

        files.Add(serverFile);

        var worldDescription = ResolveConfigFile(gameDirectory, WorldDescriptionId);
        if (worldDescription.File is { } worldFile)
        {
            files.Add(worldFile);
        }

        return new WorldConfigResponse(
            files.Select(ReadConfigFile).ToArray(),
            worldDescription.File is null ? worldDescription.Error : null);
    }

    private static WorldConfigFile ReadConfigFile(ResolvedWorldConfigFile file)
    {
        var read = ReadConfigObject(file.Path, file.Name);
        if (read.Error is not null)
        {
            return new WorldConfigFile(file.Id, file.Name, file.Path, true, false, read.Error, null, read.Version);
        }

        var content = read.Content ?? new JsonObject();
        if (file.Id == ServerDescriptionId)
        {
            RedactPassword(content);
        }

        return new WorldConfigFile(file.Id, file.Name, file.Path, read.Exists, true, null, content, read.Version);
    }

    private static WorldSettingsResponse ReadWorldSettings(ResolvedWorldConfigFile file)
    {
        var read = ReadConfigObject(file.Path, file.Name);
        if (read.Error is not null)
        {
            return WorldSettingsResponse.Unreadable(file.Path, read.Error, read.Version);
        }

        if (read.Content is null)
        {
            return WorldSettingsResponse.Empty(file.Path);
        }

        if (GetWorldSettings(read.Content) is not { } worldSettings)
        {
            return WorldSettingsResponse.Empty(file.Path, $"{file.Name} has no WorldSettings section.", read.Version);
        }

        return new WorldSettingsResponse(
            file.Path,
            true,
            ReadBoolParameters(worldSettings),
            ReadFloatParameters(worldSettings),
            ReadTagParameters(worldSettings),
            true,
            null,
            read.Version);
    }

    private static JsonObject? GetWorldSettings(JsonObject root)
    {
        var description = root.TryGetPropertyValue("WorldDescription", out var wrapped) && wrapped is JsonObject wrappedObject
            ? wrappedObject
            : root;
        return description.TryGetPropertyValue("WorldSettings", out var settings) && settings is JsonObject settingsObject
            ? settingsObject
            : null;
    }

    private static IReadOnlyList<WorldBoolParameter> ReadBoolParameters(JsonObject worldSettings)
    {
        if (!TryGetObject(worldSettings, "BoolParameters", out var parameters))
        {
            return Array.Empty<WorldBoolParameter>();
        }

        return parameters
            .Select(pair => TryReadBool(pair.Value, out var value)
                ? new WorldBoolParameter(pair.Key, ReadParameterTag(pair.Key), CreateParameterLabel(pair.Key), value)
                : null)
            .Where(static parameter => parameter is not null)
            .Cast<WorldBoolParameter>()
            .OrderBy(static parameter => parameter.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<WorldFloatParameter> ReadFloatParameters(JsonObject worldSettings)
    {
        if (!TryGetObject(worldSettings, "FloatParameters", out var parameters))
        {
            return Array.Empty<WorldFloatParameter>();
        }

        return parameters
            .Select(pair => TryReadDouble(pair.Value, out var value)
                ? new WorldFloatParameter(pair.Key, ReadParameterTag(pair.Key), CreateParameterLabel(pair.Key), value)
                : null)
            .Where(static parameter => parameter is not null)
            .Cast<WorldFloatParameter>()
            .OrderBy(static parameter => parameter.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<WorldTagParameter> ReadTagParameters(JsonObject worldSettings)
    {
        if (!TryGetObject(worldSettings, "TagParameters", out var parameters))
        {
            return Array.Empty<WorldTagParameter>();
        }

        return parameters
            .Select(pair =>
            {
                if (pair.Value is not JsonObject tagObject ||
                    !tagObject.TryGetPropertyValue("TagName", out var node) ||
                    !TryReadString(node, out var selected))
                {
                    return null;
                }

                var parameterTag = ReadParameterTag(pair.Key);
                return new WorldTagParameter(
                    pair.Key,
                    parameterTag,
                    CreateParameterLabel(pair.Key),
                    selected,
                    CreateTagOptions(parameterTag, selected));
            })
            .Where(static parameter => parameter is not null)
            .Cast<WorldTagParameter>()
            .OrderBy(static parameter => parameter.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? ApplyWorldSettingUpdates(JsonObject worldSettings, WorldSettingsUpdateRequest request)
    {
        if (request.BoolParameters is { Count: > 0 })
        {
            if (!TryGetObject(worldSettings, "BoolParameters", out var parameters))
            {
                return "WorldDescription.json has no boolean world parameters.";
            }

            foreach (var (key, value) in request.BoolParameters)
            {
                if (!parameters.ContainsKey(key))
                {
                    return $"Unsupported boolean world parameter: {ReadParameterTag(key)}.";
                }

                parameters[key] = value;
            }
        }

        if (request.FloatParameters is { Count: > 0 })
        {
            if (!TryGetObject(worldSettings, "FloatParameters", out var parameters))
            {
                return "WorldDescription.json has no numeric world parameters.";
            }

            foreach (var (key, value) in request.FloatParameters)
            {
                if (!parameters.ContainsKey(key))
                {
                    return $"Unsupported numeric world parameter: {ReadParameterTag(key)}.";
                }

                if (!double.IsFinite(value) || value < 0 || value > 20)
                {
                    return $"{CreateParameterLabel(key)} must be between 0 and 20.";
                }

                parameters[key] = value;
            }
        }

        if (request.TagParameters is { Count: > 0 })
        {
            if (!TryGetObject(worldSettings, "TagParameters", out var parameters))
            {
                return "WorldDescription.json has no selectable world parameters.";
            }

            foreach (var (key, value) in request.TagParameters)
            {
                if (!parameters.ContainsKey(key))
                {
                    return $"Unsupported selectable world parameter: {ReadParameterTag(key)}.";
                }

                if (string.IsNullOrWhiteSpace(value))
                {
                    return $"{CreateParameterLabel(key)} is required.";
                }

                parameters[key] = new JsonObject { ["TagName"] = value };
            }
        }

        return null;
    }

    private static bool TryGetObject(JsonObject parent, string propertyName, out JsonObject value)
    {
        if (parent.TryGetPropertyValue(propertyName, out var node) && node is JsonObject objectValue)
        {
            value = objectValue;
            return true;
        }

        value = new JsonObject();
        return false;
    }

    private static bool TryReadBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue jsonValue && jsonValue.TryGetValue(out value))
        {
            return true;
        }

        value = false;
        return false;
    }

    private static bool TryReadDouble(JsonNode? node, out double value)
    {
        if (node is JsonValue jsonValue && jsonValue.TryGetValue(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryReadString(JsonNode? node, out string value)
    {
        if (node is JsonValue jsonValue && jsonValue.TryGetValue(out value!) && !string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        value = "";
        return false;
    }

    private static string ReadParameterTag(string key)
    {
        try
        {
            using var document = JsonDocument.Parse(key);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("TagName", out var tagName) &&
                tagName.ValueKind == JsonValueKind.String
                    ? tagName.GetString() ?? key
                    : key;
        }
        catch (JsonException)
        {
            return key;
        }
    }

    private static string CreateParameterLabel(string key)
    {
        var tag = ReadParameterTag(key)
            .Replace("WDS.Parameter.", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Coop.", "Coop ", StringComparison.OrdinalIgnoreCase)
            .Replace('.', ' ')
            .Replace('_', ' ');
        var characters = new List<char>();
        for (var index = 0; index < tag.Length; index++)
        {
            var current = tag[index];
            if (index > 0 &&
                char.IsUpper(current) &&
                (char.IsLower(tag[index - 1]) || (index + 1 < tag.Length && char.IsLower(tag[index + 1]))) &&
                tag[index - 1] != ' ')
            {
                characters.Add(' ');
            }

            characters.Add(current);
        }

        var label = new string(characters.ToArray()).Trim();
        return string.IsNullOrWhiteSpace(label) ? key : label;
    }

    private static IReadOnlyList<string> CreateTagOptions(string parameterTag, string selected)
    {
        if (parameterTag.EndsWith("CombatDifficulty", StringComparison.OrdinalIgnoreCase))
        {
            var prefix = selected.IndexOf('.') >= 0
                ? selected[..selected.LastIndexOf('.')]
                : "WDS.Parameter.CombatDifficulty";
            return new[]
            {
                prefix + ".Easy",
                prefix + ".Normal",
                prefix + ".Hard"
            }.Append(selected)
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        return string.IsNullOrWhiteSpace(selected) ? Array.Empty<string>() : new[] { selected };
    }

    // Reads the file once: the version is the lowercase hex SHA-256 of exactly the bytes the content was parsed from.
    private static ConfigFileRead ReadConfigObject(string path, string name)
    {
        if (!File.Exists(path))
        {
            return new ConfigFileRead(null, false, null, null);
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ConfigFileRead(null, true, $"{name} could not be read.", null);
        }

        var version = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return JsonNode.Parse(reader.ReadToEnd()) is JsonObject root
                ? new ConfigFileRead(root, true, null, version)
                : new ConfigFileRead(null, true, $"{name} does not contain a JSON object.", version);
        }
        catch (JsonException)
        {
            return new ConfigFileRead(null, true, $"{name} is not valid JSON.", version);
        }
    }

    // A client that sends the version it loaded is refused when the file has changed since. No version means no check.
    private static bool VersionMismatch(string? expectedVersion, string? actualVersion)
    {
        return expectedVersion is not null && !string.Equals(expectedVersion, actualVersion, StringComparison.OrdinalIgnoreCase);
    }

    // Saving a ServerDescription.json whose WorldIslandId names no world in this install makes the game generate a new
    // world on its next start, so it is refused unless the request is forced. Returns the response to send, or null.
    private static IResult? CheckWorldIslandId(string gameDirectory, JsonObject? current, JsonObject submitted)
    {
        var before = ReadWorldIslandId(current);
        var after = ReadWorldIslandId(submitted);
        if (string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (after.Length > 0)
        {
            try
            {
                if (WindroseWorldLocator.LocateWorldDirectory(gameDirectory, after).Path is not null)
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Json(
                    new { error = "The world save data could not be read to check the WorldIslandId; nothing was changed. Resend with force to save anyway." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }

        return Results.Conflict(new
        {
            error = $"WorldIslandId {(after.Length == 0 ? "(empty)" : after)} does not match any world in this install. " +
                "Saving it would make the game create a new world. Resend with force to save anyway."
        });
    }

    private static string ReadWorldIslandId(JsonObject? serverDescription)
    {
        return serverDescription?["ServerDescription_Persistent"] is JsonObject persistent &&
            persistent["WorldIslandId"] is JsonValue value &&
            value.TryGetValue<string>(out var text)
                ? text.Trim()
                : "";
    }

    // Resolves against the install the caller names, never the live configuration, so a caller that fixed its target
    // earlier (a write under the operation slot) is not moved to another install by a server switch.
    private static ConfigFileResolution ResolveConfigFile(string gameDirectory, string id)
    {
        switch (id)
        {
            case ServerDescriptionId:
                return string.IsNullOrWhiteSpace(gameDirectory)
                    ? ConfigFileResolution.Unavailable(NoGameDirectoryMessage)
                    : ConfigFileResolution.Resolved(new ResolvedWorldConfigFile(
                        ServerDescriptionId,
                        "ServerDescription.json",
                        Path.Combine(gameDirectory, "R5", "ServerDescription.json")));
            case WorldDescriptionId:
                var lookup = WindroseWorldLocator.Locate(gameDirectory, WindroseWorldLocator.ReadWorldIslandId(gameDirectory));
                return lookup.Path is { } path
                    ? ConfigFileResolution.Resolved(new ResolvedWorldConfigFile(
                        WorldDescriptionId,
                        WindroseWorldLocator.WorldDescriptionFileName,
                        path))
                    : ConfigFileResolution.Unavailable(lookup.Error ?? WorldDescriptionUnavailableMessage);
            default:
                return ConfigFileResolution.Unavailable(null);
        }
    }

    // The client sends back the path it loaded; a different path means the active server (or world) changed since.
    private static bool MatchesExpectedPath(string? expectedPath, string actualPath)
    {
        if (expectedPath is null)
        {
            return true;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(expectedPath),
                Path.GetFullPath(actualPath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    private static void RedactPassword(JsonObject serverDescription)
    {
        if (serverDescription["ServerDescription_Persistent"] is JsonObject persistent &&
            IsPasswordSet(persistent["Password"]))
        {
            persistent["Password"] = RedactedPasswordPlaceholder;
        }
    }

    private static bool IsPasswordSet(JsonNode? password)
    {
        return password is not null &&
            !(password is JsonValue value && value.TryGetValue<string>(out var text) && text.Length == 0);
    }

    // The client received the placeholder instead of the password; keep the password that is on disk.
    private static IResult? RestoreRedactedPassword(JsonObject submitted, ConfigFileRead existing)
    {
        if (submitted["ServerDescription_Persistent"] is not JsonObject persistent ||
            persistent["Password"] is not JsonValue submittedPassword ||
            !submittedPassword.TryGetValue<string>(out var text) ||
            !string.Equals(text, RedactedPasswordPlaceholder, StringComparison.Ordinal))
        {
            return null;
        }

        if (existing.Content?["ServerDescription_Persistent"] is JsonObject current &&
            current["Password"] is { } currentPassword &&
            IsPasswordSet(currentPassword))
        {
            persistent["Password"] = currentPassword.DeepClone();
            return null;
        }

        return Results.Conflict(new
        {
            error = "The server password is hidden and the current password could not be read. Reload this page and enter the password again before saving."
        });
    }

    // Backs the current file up, then replaces it atomically. Returns the failure response, or null on success.
    private static async Task<IResult?> SaveConfigFileAsync(
        ConfigFileBackupStore backups,
        string serverId,
        ResolvedWorldConfigFile file,
        JsonNode content,
        string saveFailureMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            await backups.BackupAsync(serverId, file.Path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Results.Json(
                new { error = $"Could not back up {file.Name} before saving; nothing was changed." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var temp = file.Path + ".wrsm.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content.ToJsonString(JsonWriteOptions), cancellationToken);
            File.Move(temp, file.Path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteTemp(temp);
            return Results.Json(
                new { error = saveFailureMessage },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static void TryDeleteTemp(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static object CreateMultiplierResponse(IReadOnlyDictionary<string, decimal> values)
    {
        return new
        {
            keys = MultiplierKeys.Select(key => new
            {
                key = key.Key,
                highRisk = MultiplierRisk.IsHighRisk(key.Key),
                rebuildRequired = key.RebuildRequired,
                disabled = key.Disabled
            }),
            values
        };
    }
}

public static class MultiplierRisk
{
    private static readonly HashSet<string> HighRiskKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "xp",
        "stack_size",
        "inventory_size",
        "weight",
        "points_per_level"
    };

    public static bool IsHighRisk(string key)
    {
        return HighRiskKeys.Contains(key);
    }
}

public sealed record MultiplierUpdateRequest(IReadOnlyDictionary<string, decimal>? Values);

internal sealed record MultiplierMetadata(string Key, bool RebuildRequired, bool Disabled);

// WorldDescriptionError explains why the world file is missing from Files (no matching or ambiguous world).
public sealed record WorldConfigResponse(IReadOnlyList<WorldConfigFile> Files, string? WorldDescriptionError);

// Content is null when the file exists but could not be read (Readable false, Error says why).
// Version is the lowercase hex SHA-256 of the file bytes (null when the file does not exist); a save sends it back as ExpectedVersion.
public sealed record WorldConfigFile(
    string Id,
    string Name,
    string Path,
    bool Exists,
    bool Readable,
    string? Error,
    JsonNode? Content,
    string? Version = null);

// ExpectedPath is the path the client loaded; a different resolved path means the selected server changed.
// ExpectedVersion is the Version the client loaded; a changed file is refused. Force saves a ServerDescription.json whose
// WorldIslandId matches no world in the install.
public sealed record WorldConfigUpdateRequest(
    JsonElement Content,
    string? ExpectedPath = null,
    string? ExpectedVersion = null,
    bool Force = false);

public sealed record WorldSettingsResponse(
    string Path,
    bool Exists,
    IReadOnlyList<WorldBoolParameter> BoolParameters,
    IReadOnlyList<WorldFloatParameter> FloatParameters,
    IReadOnlyList<WorldTagParameter> TagParameters,
    bool Readable,
    string? Error,
    string? Version = null)
{
    public static WorldSettingsResponse Empty(string path, string? error = null, string? version = null)
    {
        return new WorldSettingsResponse(
            path,
            false,
            Array.Empty<WorldBoolParameter>(),
            Array.Empty<WorldFloatParameter>(),
            Array.Empty<WorldTagParameter>(),
            true,
            error,
            version);
    }

    // No world file could be resolved for the selected server.
    public static WorldSettingsResponse Unavailable(string error)
    {
        return new WorldSettingsResponse(
            "",
            false,
            Array.Empty<WorldBoolParameter>(),
            Array.Empty<WorldFloatParameter>(),
            Array.Empty<WorldTagParameter>(),
            false,
            error);
    }

    // The world file exists but is not valid JSON or could not be opened.
    public static WorldSettingsResponse Unreadable(string path, string error, string? version = null)
    {
        return new WorldSettingsResponse(
            path,
            true,
            Array.Empty<WorldBoolParameter>(),
            Array.Empty<WorldFloatParameter>(),
            Array.Empty<WorldTagParameter>(),
            false,
            error,
            version);
    }
}

public sealed record WorldBoolParameter(string Key, string TagName, string Label, bool Value);

public sealed record WorldFloatParameter(string Key, string TagName, string Label, double Value);

public sealed record WorldTagParameter(string Key, string TagName, string Label, string SelectedTagName, IReadOnlyList<string> Options);

public sealed record WorldSettingsUpdateRequest(
    IReadOnlyDictionary<string, bool>? BoolParameters,
    IReadOnlyDictionary<string, double>? FloatParameters,
    IReadOnlyDictionary<string, string>? TagParameters,
    string? ExpectedPath = null,
    string? ExpectedVersion = null);

internal sealed record ResolvedWorldConfigFile(string Id, string Name, string Path);

// The server a write works on, read once while the operation slot is held. The configuration is mutable (a server can be
// switched), so a write that re-read it between resolving the file, checking it and backing it up could mix two installs.
internal readonly record struct SelectedServer(string ServerId, string GameDirectory)
{
    public static SelectedServer Capture(WrsmConfig config)
    {
        return new SelectedServer(config.ActiveServerId, config.Operations.GameDirectory);
    }
}

internal sealed record ConfigFileResolution(ResolvedWorldConfigFile? File, string? Error)
{
    public static ConfigFileResolution Resolved(ResolvedWorldConfigFile file) => new(file, null);

    public static ConfigFileResolution Unavailable(string? error) => new(null, error);
}

// Content is null when the file is missing or unreadable; Error is set only when it exists but cannot be used.
internal sealed record ConfigFileRead(JsonObject? Content, bool Exists, string? Error, string? Version);

