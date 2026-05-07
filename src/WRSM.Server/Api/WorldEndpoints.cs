using System.Globalization;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class WorldEndpoints
{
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

    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>> Presets =
        new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.OrdinalIgnoreCase)
        {
            ["balanced"] = new Dictionary<string, decimal>
            {
                ["xp"] = 1m,
                ["loot"] = 1m,
                ["harvest_yield"] = 1m
            },
            ["harvest"] = new Dictionary<string, decimal>
            {
                ["loot"] = 1.5m,
                ["harvest_yield"] = 2m
            },
            ["event"] = new Dictionary<string, decimal>
            {
                ["xp"] = 2m,
                ["loot"] = 2m,
                ["harvest_yield"] = 2m
            }
        };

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

            if (ResolveConfigFile(config, "world-description") is not { } file)
            {
                return Results.Ok(WorldSettingsResponse.Empty(""));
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
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            if (ResolveConfigFile(config, "world-description") is not { } file)
            {
                return Results.NotFound(new { error = "WorldDescription.json is not available for the selected server." });
            }

            JsonObject root;
            try
            {
                root = ReadConfigContent(file.Path) as JsonObject ?? new JsonObject();
                var worldSettings = GetOrCreateWorldSettings(root);
                if (ApplyWorldSettingUpdates(worldSettings, request) is { } error)
                {
                    return Results.BadRequest(new { error });
                }

                Directory.CreateDirectory(Path.GetDirectoryName(file.Path) ?? config.Operations.GameDirectory);
                var temp = file.Path + ".wrsm.tmp";
                await File.WriteAllTextAsync(temp, root.ToJsonString(JsonWriteOptions), ct);
                File.Move(temp, file.Path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return Results.Json(
                    new { error = "World settings could not be saved." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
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

            return Results.Ok(new WorldConfigResponse(ReadConfigFiles(config)));
        });

        app.MapPut("/api/v1/world/config/{id}", async (
            HttpContext http,
            string id,
            WorldConfigUpdateRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var file = ResolveConfigFile(config, id);
            if (file is null)
            {
                return Results.NotFound(new { error = "Config file is not available for the selected server." });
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

            if (content is not JsonObject)
            {
                return Results.BadRequest(new { error = "Config content must be a JSON object." });
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file.Path) ?? config.Operations.GameDirectory);
                var temp = file.Path + ".wrsm.tmp";
                await File.WriteAllTextAsync(temp, content.ToJsonString(JsonWriteOptions), ct);
                File.Move(temp, file.Path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Json(
                    new { error = "Config file could not be saved." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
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

            if (dataFiles.ReadHealth() is not null)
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

    private static IReadOnlyList<WorldConfigFile> ReadConfigFiles(WrsmConfig config)
    {
        var files = new List<ResolvedWorldConfigFile>
        {
            new(
                "server-description",
                "ServerDescription.json",
                Path.Combine(config.Operations.GameDirectory, "R5", "ServerDescription.json"))
        };

        if (ResolveConfigFile(config, "world-description") is { } worldDescription)
        {
            files.Add(worldDescription);
        }

        return files.Select(ReadConfigFile).ToArray();
    }

    private static WorldConfigFile ReadConfigFile(ResolvedWorldConfigFile file)
    {
        return new WorldConfigFile(
            file.Id,
            file.Name,
            file.Path,
            File.Exists(file.Path),
            ReadConfigContent(file.Path));
    }

    private static WorldSettingsResponse ReadWorldSettings(ResolvedWorldConfigFile file)
    {
        var content = ReadConfigContent(file.Path) as JsonObject ?? new JsonObject();
        var worldSettings = GetWorldSettings(content);
        if (!File.Exists(file.Path) || worldSettings is null)
        {
            return WorldSettingsResponse.Empty(file.Path);
        }

        return new WorldSettingsResponse(
            file.Path,
            true,
            ReadBoolParameters(worldSettings),
            ReadFloatParameters(worldSettings),
            ReadTagParameters(worldSettings));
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

    private static JsonObject GetOrCreateWorldSettings(JsonObject root)
    {
        var description = root.TryGetPropertyValue("WorldDescription", out var wrapped) && wrapped is JsonObject wrappedObject
            ? wrappedObject
            : root;
        return GetOrCreateObject(description, "WorldSettings");
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string propertyName)
    {
        if (parent.TryGetPropertyValue(propertyName, out var node) && node is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        parent[propertyName] = created;
        return created;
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

    private static JsonNode ReadConfigContent(string path)
    {
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) ?? new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new JsonObject();
        }
    }

    private static ResolvedWorldConfigFile? ResolveConfigFile(WrsmConfig config, string id)
    {
        return id switch
        {
            "server-description" => new ResolvedWorldConfigFile(
                "server-description",
                "ServerDescription.json",
                Path.Combine(config.Operations.GameDirectory, "R5", "ServerDescription.json")),
            "world-description" => FindWorldDescriptionPath(config) is { } path
                ? new ResolvedWorldConfigFile("world-description", "WorldDescription.json", path)
                : null,
            _ => null
        };
    }

    private static string? FindWorldDescriptionPath(WrsmConfig config)
    {
        var saveProfiles = Path.Combine(config.Operations.GameDirectory, "R5", "Saved", "SaveProfiles");
        if (!Directory.Exists(saveProfiles))
        {
            return null;
        }

        var worldIslandId = ReadWorldIslandId(config);
        var files = Directory
            .EnumerateFiles(saveProfiles, "WorldDescription.json", SearchOption.AllDirectories)
            .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (!string.IsNullOrWhiteSpace(worldIslandId))
        {
            var match = files.FirstOrDefault(path =>
                string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), worldIslandId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return files.FirstOrDefault();
    }

    private static string ReadWorldIslandId(WrsmConfig config)
    {
        var path = Path.Combine(config.Operations.GameDirectory, "R5", "ServerDescription.json");
        if (!File.Exists(path))
        {
            return "";
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("ServerDescription_Persistent", out var persistent) &&
                persistent.ValueKind == JsonValueKind.Object &&
                persistent.TryGetProperty("WorldIslandId", out var worldIslandId) &&
                worldIslandId.ValueKind == JsonValueKind.String
                    ? worldIslandId.GetString() ?? ""
                    : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "";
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

    private static bool TryValidateMultiplierValues(
        IReadOnlyDictionary<string, decimal>? values,
        out string error)
    {
        error = "";
        if (values is null || values.Count == 0)
        {
            error = "At least one multiplier value is required.";
            return false;
        }

        foreach (var (key, value) in values)
        {
            var metadata = MultiplierKeys.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase));
            if (metadata is null || metadata.Disabled)
            {
                error = $"Unsupported multiplier key: {key}.";
                return false;
            }

            if (value < 0 || value > 20)
            {
                error = $"Multiplier {key} must be between 0 and 20.";
                return false;
            }
        }

        return true;
    }

    private static async Task<RconResult> ApplyAuditedMultipliersAsync(
        IWindrosePlusClient windrose,
        AuditLog audit,
        string admin,
        string action,
        string target,
        IReadOnlyDictionary<string, decimal> values,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        RconResult result;
        try
        {
            result = await ApplyMultipliersAsync(windrose, values, ct);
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
                target,
                result.Success,
                result.Message,
                watch.ElapsedMilliseconds),
            ct);

        return result;
    }

    private static async Task<RconResult> ApplyMultipliersAsync(
        IWindrosePlusClient windrose,
        IReadOnlyDictionary<string, decimal> values,
        CancellationToken ct)
    {
        foreach (var (key, value) in values.OrderBy(pair => GetMultiplierOrder(pair.Key)))
        {
            var result = await windrose.SendRconAsync(
                "wp.multiplier " + key.ToLowerInvariant() + " " + value.ToString("0.###", CultureInfo.InvariantCulture),
                ct);
            if (!result.Success)
            {
                return result;
            }
        }

        return await windrose.SendRconAsync("wp.reload", ct);
    }

    private static int GetMultiplierOrder(string key)
    {
        for (var index = 0; index < MultiplierKeys.Count; index++)
        {
            if (string.Equals(MultiplierKeys[index].Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return int.MaxValue;
    }

    private static string CreateMultiplierTarget(IReadOnlyDictionary<string, decimal> values)
    {
        return string.Join(",", values.Keys.OrderBy(GetMultiplierOrder).Select(key => key.ToLowerInvariant()));
    }

    private static string CreateFailureMessage(Exception exception)
    {
        return string.IsNullOrWhiteSpace(exception.Message)
            ? $"RCON request failed: {exception.GetType().Name}"
            : $"RCON request failed: {exception.Message}";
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

public sealed record WorldConfigResponse(IReadOnlyList<WorldConfigFile> Files);

public sealed record WorldConfigFile(string Id, string Name, string Path, bool Exists, JsonNode Content);

public sealed record WorldConfigUpdateRequest(JsonElement Content);

public sealed record WorldSettingsResponse(
    string Path,
    bool Exists,
    IReadOnlyList<WorldBoolParameter> BoolParameters,
    IReadOnlyList<WorldFloatParameter> FloatParameters,
    IReadOnlyList<WorldTagParameter> TagParameters)
{
    public static WorldSettingsResponse Empty(string path)
    {
        return new WorldSettingsResponse(
            path,
            false,
            Array.Empty<WorldBoolParameter>(),
            Array.Empty<WorldFloatParameter>(),
            Array.Empty<WorldTagParameter>());
    }
}

public sealed record WorldBoolParameter(string Key, string TagName, string Label, bool Value);

public sealed record WorldFloatParameter(string Key, string TagName, string Label, double Value);

public sealed record WorldTagParameter(string Key, string TagName, string Label, string SelectedTagName, IReadOnlyList<string> Options);

public sealed record WorldSettingsUpdateRequest(
    IReadOnlyDictionary<string, bool>? BoolParameters,
    IReadOnlyDictionary<string, double>? FloatParameters,
    IReadOnlyDictionary<string, string>? TagParameters);

internal sealed record ResolvedWorldConfigFile(string Id, string Name, string Path);

