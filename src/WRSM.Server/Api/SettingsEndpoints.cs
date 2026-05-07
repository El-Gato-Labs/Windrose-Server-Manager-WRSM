using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class SettingsEndpoints
{
    public static void MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/settings", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            CapabilityService capabilities) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(CreateSettingsResponse(config, capabilities));
        });

        app.MapPost("/api/v1/settings/path-picker", async (
            SettingsPathPickerRequest request,
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IFolderPicker picker,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out _);
            if (guard is not null)
            {
                return guard;
            }

            if (!IsSupportedSettingsPathKind(request.Kind))
            {
                return Results.BadRequest(new { error = "Settings path picker kind must be steamCmdPath or backupDirectory." });
            }

            var result = await PickSettingsPathAsync(request.Kind, picker, ct);
            if (!result.Success || string.IsNullOrWhiteSpace(result.Path))
            {
                return Results.Json(new { error = result.Message }, statusCode: StatusCodes.Status409Conflict);
            }

            if (!TryValidatePickedSettingsPath(request.Kind, result.Path, out var normalized, out var error))
            {
                return Results.BadRequest(new { error });
            }

            return Results.Ok(new SettingsPathPickerResponse(normalized));
        });

        app.MapPut("/api/v1/settings", async (
            HttpContext http,
            JsonElement request,
            SessionStore sessions,
            CsrfService csrf,
            WrsmConfig config,
            IServiceProvider services,
            CapabilityService capabilities,
            AuditLog audit,
            ServerOperationStore operationStore,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out var token, out var session))
            {
                return Results.Unauthorized();
            }

            if (!http.Request.Headers.TryGetValue("X-WRSM-CSRF", out var csrfToken) ||
                !csrf.Validate(token, csrfToken.ToString()))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var configStore = services.GetService<WrsmConfigStore>();
            if (configStore is null)
            {
                return Results.Json(
                    new { error = "Settings persistence is not configured." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var candidate = CopyConfig(config);
            if (!TryApplySettingsPatch(request, candidate, out var target, out var gameServerPatch, out var validationError))
            {
                return Results.BadRequest(new { error = validationError });
            }

            if (gameServerPatch is not null)
            {
                try
                {
                    ApplyGameServerPatch(config, gameServerPatch);
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    return Results.Json(
                        new { error = "Server identity settings could not be saved." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            }

            try
            {
                await configStore.SaveAsync(candidate, ct);
            }
            catch (Exception)
            {
                return Results.Json(
                    new { error = "Settings could not be saved." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            ApplyConfig(config, candidate);
            operationStore.SetWatchdogEnabled(config.Operations.Watchdog.Enabled);
            await audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    session.UserName,
                    "settings.update",
                    target,
                    true,
                    "saved",
                    0),
                ct);

            return Results.Ok(CreateSettingsResponse(config, capabilities));
        });
    }

    private static bool IsSupportedSettingsPathKind(string kind)
    {
        return kind is "steamCmdPath" or "backupDirectory";
    }

    private static async Task<FolderPickerResult> PickSettingsPathAsync(
        string kind,
        IFolderPicker picker,
        CancellationToken cancellationToken)
    {
        return kind switch
        {
            "steamCmdPath" => await picker.PickFileAsync(
                "Choose SteamCMD executable",
                "SteamCMD executable (steamcmd.exe)|steamcmd.exe",
                "steamcmd.exe",
                cancellationToken),
            "backupDirectory" => await picker.PickFolderAsync("Choose backup directory", cancellationToken),
            _ => new FolderPickerResult(false, null, "Settings path picker kind must be steamCmdPath or backupDirectory.")
        };
    }

    private static bool TryValidatePickedSettingsPath(string kind, string path, out string normalized, out string error)
    {
        return kind switch
        {
            "steamCmdPath" => LocalPathPolicy.TryNormalizeSteamCmdPath(path, "steamCmdPath", allowEmpty: false, out normalized, out error),
            "backupDirectory" => LocalPathPolicy.TryNormalizeLocalDirectoryPath(path, "backupDirectory", allowEmpty: false, out normalized, out error),
            _ => FailUnknownPickerKind(out normalized, out error)
        };
    }

    private static bool FailUnknownPickerKind(out string normalized, out string error)
    {
        normalized = "";
        error = "Settings path picker kind must be steamCmdPath or backupDirectory.";
        return false;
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

    private static object CreateSettingsResponse(WrsmConfig config, CapabilityService capabilities)
    {
        var gameServer = ReadGameServerSettings(config);
        return new
        {
            server = new
            {
                host = config.Server.BindAddress,
                bindAddress = config.Server.BindAddress,
                port = config.Server.Port,
                basePath = "/wrsm",
                apiBasePath = "/api/v1"
            },
            windrosePlus = new
            {
                baseUrl = config.WindrosePlus.BaseUrl,
                configured = !string.IsNullOrWhiteSpace(config.WindrosePlus.BaseUrl),
                rconConfigured = !string.IsNullOrWhiteSpace(config.WindrosePlus.RconPassword),
                timeoutSeconds = config.WindrosePlus.TimeoutSeconds
            },
            gameServer = new
            {
                serverDescriptionPath = gameServer.ServerDescriptionPath,
                serverName = gameServer.ServerName,
                isPasswordProtected = gameServer.IsPasswordProtected,
                passwordConfigured = gameServer.PasswordConfigured,
                password = "",
                maxPlayerCount = gameServer.MaxPlayerCount,
                inviteCode = gameServer.InviteCode,
                region = gameServer.Region,
                directConnectionPort = gameServer.DirectConnectionPort
            },
            operations = new
            {
                gameDirectory = config.Operations.GameDirectory,
                gameLauncher = config.Operations.GameLauncher,
                windrosePlusLauncher = config.Operations.WindrosePlusLauncher,
                steamCmdPath = config.Operations.SteamCmdPath,
                steamAppId = config.Operations.SteamAppId,
                gameProcessNames = config.Operations.GameProcessNames,
                windrosePlusProcessNames = config.Operations.WindrosePlusProcessNames,
                watchdog = new
                {
                    enabled = config.Operations.Watchdog.Enabled,
                    intervalSeconds = config.Operations.Watchdog.IntervalSeconds,
                    registerHostedService = config.Operations.Watchdog.RegisterHostedService
                },
                scheduledRestart = new
                {
                    enabled = config.Operations.ScheduledRestart.Enabled,
                    timeOfDay = config.Operations.ScheduledRestart.TimeOfDay,
                    timeZoneId = config.Operations.ScheduledRestart.TimeZoneId,
                    updateFirst = config.Operations.ScheduledRestart.UpdateFirst,
                    actor = config.Operations.ScheduledRestart.Actor,
                    registerHostedService = config.Operations.ScheduledRestart.RegisterHostedService
                }
            },
            backups = new
            {
                directory = config.Backups.GetEffectiveDirectory(),
                hourlyTaskName = config.Backups.HourlyTaskName,
                dailyTaskName = config.Backups.DailyTaskName,
                registerHostedService = config.Backups.RegisterHostedService,
                hourlyEnabled = config.Backups.HourlyEnabled,
                dailyEnabled = config.Backups.DailyEnabled,
                hourlyMinute = config.Backups.HourlyMinute,
                dailyTimeOfDay = config.Backups.DailyTimeOfDay,
                timeZoneId = config.Backups.TimeZoneId,
                actor = config.Backups.Actor
            },
            auth = new
            {
                configured = config.Auth.Enabled && !string.IsNullOrWhiteSpace(config.Auth.PasswordHash),
                firstRunPasswordConfigured = config.Auth.Enabled && !string.IsNullOrWhiteSpace(config.Auth.FirstRunPassword)
            },
            diagnostics = new
            {
                windrosePlusConfigured = !string.IsNullOrWhiteSpace(config.WindrosePlus.BaseUrl),
                gameDirectoryExists = Directory.Exists(config.Operations.GameDirectory),
                gameLauncherExists = File.Exists(config.Operations.GameLauncher),
                windrosePlusLauncherExists = File.Exists(config.Operations.WindrosePlusLauncher),
                steamCmdExists = File.Exists(config.Operations.SteamCmdPath),
                capabilities = capabilities.GetCapabilities()
            }
        };
    }

    private static bool TryApplySettingsPatch(
        JsonElement request,
        WrsmConfig config,
        out string target,
        out GameServerPatch? gameServerPatch,
        out string error)
    {
        target = "";
        gameServerPatch = null;
        error = "";

        if (request.ValueKind != JsonValueKind.Object)
        {
            error = "Settings request must be an object.";
            return false;
        }

        var targetParts = new List<string>();
        var hasOperations = false;
        var hasBackups = false;
        var hasGameServer = false;
        JsonElement operations = default;
        JsonElement backups = default;
        JsonElement gameServer = default;
        foreach (var property in request.EnumerateObject())
        {
            if (string.Equals(property.Name, "gameServer", StringComparison.Ordinal))
            {
                if (hasGameServer)
                {
                    error = "Duplicate game server settings are not supported.";
                    return false;
                }

                hasGameServer = true;
                gameServer = property.Value;
                continue;
            }

            if (string.Equals(property.Name, "operations", StringComparison.Ordinal))
            {
                if (hasOperations)
                {
                    error = "Duplicate operations settings are not supported.";
                    return false;
                }

                hasOperations = true;
                operations = property.Value;
                continue;
            }

            if (string.Equals(property.Name, "backups", StringComparison.Ordinal))
            {
                if (hasBackups)
                {
                    error = "Duplicate backup settings are not supported.";
                    return false;
                }

                hasBackups = true;
                backups = property.Value;
                continue;
            }

            error = $"Unsupported settings field: {property.Name}.";
            return false;
        }

        if (!hasOperations && !hasBackups && !hasGameServer)
        {
            error = "No supported settings fields were provided.";
            return false;
        }

        var updatedOperations = CopyOperationsConfig(config.Operations);
        if (hasOperations)
        {
            if (!TryApplyOperationsPatch(operations, updatedOperations, out var operationsTarget, out error))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(operationsTarget))
            {
                targetParts.Add(operationsTarget);
            }
        }

        var updatedBackups = CopyBackupsConfig(config.Backups);
        if (hasBackups)
        {
            if (!TryApplyBackupsPatch(backups, updatedBackups, out var backupsTarget, out error))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(backupsTarget))
            {
                targetParts.Add(backupsTarget);
            }
        }

        if (hasGameServer)
        {
            if (!TryReadGameServerPatch(gameServer, out gameServerPatch, out var gameServerTarget, out error))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(gameServerTarget))
            {
                targetParts.Add(gameServerTarget);
            }
        }

        target = string.Join(",", targetParts);
        if (string.IsNullOrWhiteSpace(target))
        {
            error = "No supported settings fields were provided.";
            return false;
        }

        config.Operations = updatedOperations;
        config.Backups = updatedBackups;
        return true;
    }

    private static GameServerSettings ReadGameServerSettings(WrsmConfig config)
    {
        var path = GetServerDescriptionPath(config);
        if (!File.Exists(path))
        {
            return new GameServerSettings(path, DefaultServerName(config), false, false, "", 0, "", "", 0);
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var persistent = ReadPersistentDescription(document.RootElement);
            var password = ReadString(persistent, "Password");
            var serverName = ReadString(persistent, "ServerName");
            var worldIslandId = ReadString(persistent, "WorldIslandId");
            var worldName = ReadWorldName(config, worldIslandId);
            return new GameServerSettings(
                path,
                FirstNonBlank(serverName, worldName, DefaultServerName(config)),
                ReadBool(persistent, "IsPasswordProtected"),
                !string.IsNullOrWhiteSpace(password),
                password,
                ReadInt(persistent, "MaxPlayerCount"),
                ReadString(persistent, "InviteCode"),
                ReadString(persistent, "UserSelectedRegion"),
                ReadInt(persistent, "DirectConnectionServerPort"));
        }
        catch (JsonException)
        {
            return new GameServerSettings(path, DefaultServerName(config), false, false, "", 0, "", "", 0);
        }
    }

    private static string DefaultServerName(WrsmConfig config)
    {
        var name = Path.GetFileName(config.Operations.GameDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(name) ? "Windrose Dedicated Server" : name;
    }

    private static string FirstNonBlank(params string[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return "";
    }

    private static string ReadWorldName(WrsmConfig config, string worldIslandId)
    {
        var path = FindWorldDescriptionPath(config, worldIslandId);
        if (path is null || !File.Exists(path))
        {
            return "";
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var description = root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("WorldDescription", out var nested) &&
                nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;
            return ReadString(description, "WorldName");
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static JsonElement ReadPersistentDescription(JsonElement root)
    {
        return root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("ServerDescription_Persistent", out var persistent) &&
            persistent.ValueKind == JsonValueKind.Object
            ? persistent
            : default;
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static bool ReadBool(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            value.GetBoolean();
    }

    private static int ReadInt(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.TryGetInt32(out var result)
            ? result
            : 0;
    }

    private static bool TryReadGameServerPatch(
        JsonElement gameServer,
        out GameServerPatch patch,
        out string target,
        out string error)
    {
        patch = new GameServerPatch();
        target = "";
        error = "";
        var changed = new List<string>();

        if (gameServer.ValueKind != JsonValueKind.Object)
        {
            error = "Game server settings must be an object.";
            return false;
        }

        foreach (var property in gameServer.EnumerateObject())
        {
            switch (property.Name)
            {
                case "serverName":
                    if (!TryReadSafeString(property.Value, "gameServer.serverName", 80, allowEmpty: true, out var serverName, out error))
                    {
                        return false;
                    }

                    patch.ServerName = serverName;
                    changed.Add(property.Name);
                    break;
                case "isPasswordProtected":
                    if (!TryReadBool(property.Value, "gameServer.isPasswordProtected", out var isPasswordProtected, out error))
                    {
                        return false;
                    }

                    patch.IsPasswordProtected = isPasswordProtected;
                    changed.Add(property.Name);
                    break;
                case "password":
                    if (!TryReadSafeString(property.Value, "gameServer.password", 128, allowEmpty: true, out var password, out error))
                    {
                        return false;
                    }

                    patch.Password = password;
                    patch.HasPassword = true;
                    changed.Add(property.Name);
                    break;
                case "maxPlayerCount":
                    if (!property.Value.TryGetInt32(out var maxPlayerCount) ||
                        maxPlayerCount < 1 ||
                        maxPlayerCount > 128)
                    {
                        error = "gameServer.maxPlayerCount must be between 1 and 128.";
                        return false;
                    }

                    patch.MaxPlayerCount = maxPlayerCount;
                    changed.Add(property.Name);
                    break;
                case "region":
                    if (!TryReadSafeString(property.Value, "gameServer.region", 32, allowEmpty: true, out var region, out error))
                    {
                        return false;
                    }

                    patch.Region = region;
                    changed.Add(property.Name);
                    break;
                case "directConnectionPort":
                    if (!property.Value.TryGetInt32(out var directConnectionPort) ||
                        directConnectionPort < 1 ||
                        directConnectionPort > 65535)
                    {
                        error = "gameServer.directConnectionPort must be between 1 and 65535.";
                        return false;
                    }

                    patch.DirectConnectionPort = directConnectionPort;
                    changed.Add(property.Name);
                    break;
                default:
                    error = $"Unsupported gameServer setting: {property.Name}.";
                    return false;
            }
        }

        target = string.Join(",", changed.Select(name => "gameServer." + name));
        return true;
    }

    private static void ApplyGameServerPatch(WrsmConfig config, GameServerPatch patch)
    {
        var path = GetServerDescriptionPath(config);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? config.Operations.GameDirectory);
        var root = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
            : new JsonObject { ["Version"] = 1 };
        var persistent = root["ServerDescription_Persistent"] as JsonObject;
        if (persistent is null)
        {
            persistent = new JsonObject();
            root["ServerDescription_Persistent"] = persistent;
        }

        if (patch.ServerName is not null)
        {
            persistent["ServerName"] = patch.ServerName;
            UpdateWorldName(config, ReadJsonString(persistent, "WorldIslandId"), patch.ServerName);
        }

        if (patch.IsPasswordProtected.HasValue)
        {
            persistent["IsPasswordProtected"] = patch.IsPasswordProtected.Value;
        }

        if (patch.HasPassword)
        {
            persistent["Password"] = patch.Password ?? "";
        }

        if (patch.MaxPlayerCount.HasValue)
        {
            persistent["MaxPlayerCount"] = patch.MaxPlayerCount.Value;
        }

        if (patch.Region is not null)
        {
            persistent["UserSelectedRegion"] = patch.Region;
        }

        if (patch.DirectConnectionPort.HasValue)
        {
            persistent["DirectConnectionServerPort"] = patch.DirectConnectionPort.Value;
        }

        var temp = path + ".wrsm.tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, overwrite: true);
    }

    private static string GetServerDescriptionPath(WrsmConfig config)
    {
        return Path.Combine(config.Operations.GameDirectory, "R5", "ServerDescription.json");
    }

    private static string? FindWorldDescriptionPath(WrsmConfig config, string worldIslandId)
    {
        if (string.IsNullOrWhiteSpace(worldIslandId))
        {
            return null;
        }

        var saveProfiles = Path.Combine(config.Operations.GameDirectory, "R5", "Saved", "SaveProfiles");
        if (!Directory.Exists(saveProfiles))
        {
            return null;
        }

        return Directory
            .EnumerateFiles(saveProfiles, "WorldDescription.json", SearchOption.AllDirectories)
            .FirstOrDefault(path => Path.GetFileName(Path.GetDirectoryName(path)) == worldIslandId);
    }

    private static void UpdateWorldName(WrsmConfig config, string worldIslandId, string worldName)
    {
        var path = FindWorldDescriptionPath(config, worldIslandId);
        if (path is null)
        {
            return;
        }

        var root = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()
            : new JsonObject();
        var description = root["WorldDescription"] as JsonObject;
        if (description is null)
        {
            description = new JsonObject();
            root["WorldDescription"] = description;
        }

        description["WorldName"] = worldName;

        var temp = path + ".wrsm.tmp";
        File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, overwrite: true);
    }

    private static string ReadJsonString(JsonObject obj, string propertyName)
    {
        return obj.TryGetPropertyValue(propertyName, out var node) &&
            node is JsonValue value &&
            value.TryGetValue<string>(out var result)
            ? result
            : "";
    }

    private static bool TryReadSafeString(
        JsonElement value,
        string name,
        int maxLength,
        bool allowEmpty,
        out string result,
        out string error)
    {
        result = "";
        error = "";
        if (value.ValueKind != JsonValueKind.String)
        {
            error = $"{name} must be a string.";
            return false;
        }

        result = value.GetString() ?? "";
        if (!allowEmpty && string.IsNullOrWhiteSpace(result))
        {
            error = $"{name} cannot be empty.";
            return false;
        }

        if (result.Length > maxLength)
        {
            error = $"{name} must be {maxLength} characters or fewer.";
            return false;
        }

        if (result.Any(char.IsControl))
        {
            error = $"{name} cannot contain control characters.";
            return false;
        }

        return true;
    }

    private sealed record GameServerSettings(
        string ServerDescriptionPath,
        string ServerName,
        bool IsPasswordProtected,
        bool PasswordConfigured,
        string Password,
        int MaxPlayerCount,
        string InviteCode,
        string Region,
        int DirectConnectionPort);

    private sealed class GameServerPatch
    {
        public string? ServerName { get; set; }

        public bool? IsPasswordProtected { get; set; }

        public bool HasPassword { get; set; }

        public string? Password { get; set; }

        public int? MaxPlayerCount { get; set; }

        public string? Region { get; set; }

        public int? DirectConnectionPort { get; set; }
    }

    private static WrsmConfig CopyConfig(WrsmConfig source)
    {
        return new WrsmConfig
        {
            Server = new WrsmServerConfig
            {
                BindAddress = source.Server.BindAddress,
                Port = source.Server.Port
            },
            Auth = new WrsmAuthConfig
            {
                Enabled = source.Auth.Enabled,
                PasswordHash = source.Auth.PasswordHash,
                FirstRunPassword = source.Auth.FirstRunPassword
            },
            WindrosePlus = new WindrosePlusConfig
            {
                BaseUrl = source.WindrosePlus.BaseUrl,
                RconPassword = source.WindrosePlus.RconPassword,
                TimeoutSeconds = source.WindrosePlus.TimeoutSeconds
            },
            Operations = CopyOperationsConfig(source.Operations),
            Backups = CopyBackupsConfig(source.Backups),
            Servers = source.Servers.Select(CopyManagedServer).ToList(),
            ActiveServerId = source.ActiveServerId,
            AutoStartServerOnAppLaunch = source.AutoStartServerOnAppLaunch
        };
    }

    private static void ApplyConfig(WrsmConfig destination, WrsmConfig source)
    {
        destination.Server = source.Server;
        destination.Auth = source.Auth;
        destination.WindrosePlus = source.WindrosePlus;
        destination.Operations = source.Operations;
        destination.Backups = source.Backups;
        destination.Servers = source.Servers;
        destination.ActiveServerId = source.ActiveServerId;
        destination.AutoStartServerOnAppLaunch = source.AutoStartServerOnAppLaunch;
    }

    private static WrsmManagedServerConfig CopyManagedServer(WrsmManagedServerConfig source)
    {
        return new WrsmManagedServerConfig
        {
            Id = source.Id,
            Name = source.Name,
            InstallDir = source.InstallDir,
            GameLauncher = source.GameLauncher,
            WindrosePlusLauncher = source.WindrosePlusLauncher,
            WindrosePlusBaseUrl = source.WindrosePlusBaseUrl,
            RconPassword = source.RconPassword,
            AutoStartOnAppLaunch = source.AutoStartOnAppLaunch
        };
    }

    private static WrsmOperationsConfig CopyOperationsConfig(WrsmOperationsConfig source)
    {
        return new WrsmOperationsConfig
        {
            GameDirectory = source.GameDirectory,
            GameLauncher = source.GameLauncher,
            WindrosePlusLauncher = source.WindrosePlusLauncher,
            SteamCmdPath = source.SteamCmdPath,
            SteamAppId = source.SteamAppId,
            GameProcessNames = source.GameProcessNames.ToArray(),
            WindrosePlusProcessNames = source.WindrosePlusProcessNames.ToArray(),
            Watchdog = new WrsmWatchdogConfig
            {
                Enabled = source.Watchdog.Enabled,
                IntervalSeconds = source.Watchdog.IntervalSeconds,
                RegisterHostedService = source.Watchdog.RegisterHostedService
            },
            ScheduledRestart = new WrsmScheduledRestartConfig
            {
                Enabled = source.ScheduledRestart.Enabled,
                TimeOfDay = source.ScheduledRestart.TimeOfDay,
                TimeZoneId = source.ScheduledRestart.TimeZoneId,
                UpdateFirst = source.ScheduledRestart.UpdateFirst,
                Actor = source.ScheduledRestart.Actor,
                RegisterHostedService = source.ScheduledRestart.RegisterHostedService
            }
        };
    }

    private static WrsmBackupsConfig CopyBackupsConfig(WrsmBackupsConfig source)
    {
        return new WrsmBackupsConfig
        {
            Directory = source.Directory,
            ScriptPath = source.ScriptPath,
            DailyTaskName = source.DailyTaskName,
            HourlyTaskName = source.HourlyTaskName,
            RegisterHostedService = source.RegisterHostedService,
            HourlyEnabled = source.HourlyEnabled,
            DailyEnabled = source.DailyEnabled,
            HourlyMinute = source.HourlyMinute,
            DailyTimeOfDay = source.DailyTimeOfDay,
            TimeZoneId = source.TimeZoneId,
            Actor = source.Actor
        };
    }

    private static bool TryApplyOperationsPatch(
        JsonElement operations,
        WrsmOperationsConfig config,
        out string target,
        out string error)
    {
        var changed = new List<string>();
        target = "";
        error = "";

        if (operations.ValueKind != JsonValueKind.Object)
        {
            error = "Operations settings must be an object.";
            return false;
        }

        foreach (var property in operations.EnumerateObject())
        {
            switch (property.Name)
            {
                case "gameDirectory":
                case "gameLauncher":
                case "windrosePlusLauncher":
                    error = $"{property.Name} cannot be changed through the settings API.";
                    return false;
                case "steamCmdPath":
                    if (!TryReadPath(
                        property.Value,
                        property.Name,
                        LocalPathPolicy.TryNormalizeSteamCmdPath,
                        out var steamCmdPath,
                        out error))
                    {
                        return false;
                    }

                    config.SteamCmdPath = steamCmdPath;
                    changed.Add(property.Name);
                    break;
                case "steamAppId":
                    if (!TryReadSteamAppId(property.Value, out var steamAppId, out error))
                    {
                        return false;
                    }

                    config.SteamAppId = steamAppId;
                    changed.Add(property.Name);
                    break;
                case "gameProcessNames":
                case "windrosePlusProcessNames":
                    error = $"{property.Name} cannot be changed through the settings API.";
                    return false;
                case "watchdog":
                    if (!TryApplyWatchdogPatch(property.Value, config.Watchdog, out error, out var watchdogChanged))
                    {
                        return false;
                    }

                    changed.AddRange(watchdogChanged.Select(name => "watchdog." + name));
                    break;
                case "scheduledRestart":
                    if (!TryApplyScheduledRestartPatch(property.Value, config.ScheduledRestart, out error, out var scheduledRestartChanged))
                    {
                        return false;
                    }

                    changed.AddRange(scheduledRestartChanged.Select(name => "scheduledRestart." + name));
                    break;
                default:
                    error = $"Unsupported operations setting: {property.Name}.";
                    return false;
            }
        }

        target = string.Join(",", changed);
        return true;
    }

    private static bool TryApplyScheduledRestartPatch(
        JsonElement scheduledRestart,
        WrsmScheduledRestartConfig config,
        out string error,
        out IReadOnlyList<string> changed)
    {
        var changedFields = new List<string>();
        changed = changedFields;
        error = "";

        if (scheduledRestart.ValueKind != JsonValueKind.Object)
        {
            error = "scheduledRestart settings must be an object.";
            return false;
        }

        foreach (var property in scheduledRestart.EnumerateObject())
        {
            switch (property.Name)
            {
                case "enabled":
                    if (!TryReadBool(property.Value, "scheduledRestart.enabled", out var enabled, out error))
                    {
                        return false;
                    }

                    config.Enabled = enabled;
                    changedFields.Add(property.Name);
                    break;
                case "timeOfDay":
                    if (!TryReadTimeOfDay(property.Value, "scheduledRestart.timeOfDay", out var timeOfDay, out error))
                    {
                        return false;
                    }

                    config.TimeOfDay = timeOfDay;
                    changedFields.Add(property.Name);
                    break;
                case "timeZoneId":
                    if (!TryReadTimeZoneId(property.Value, "scheduledRestart.timeZoneId", out var timeZoneId, out error))
                    {
                        return false;
                    }

                    config.TimeZoneId = timeZoneId;
                    changedFields.Add(property.Name);
                    break;
                case "updateFirst":
                    if (!TryReadBool(property.Value, "scheduledRestart.updateFirst", out var updateFirst, out error))
                    {
                        return false;
                    }

                    config.UpdateFirst = updateFirst;
                    changedFields.Add(property.Name);
                    break;
                default:
                    error = $"Unsupported scheduledRestart setting: {property.Name}.";
                    return false;
            }
        }

        return true;
    }

    private static bool TryApplyBackupsPatch(
        JsonElement backups,
        WrsmBackupsConfig config,
        out string target,
        out string error)
    {
        var changed = new List<string>();
        target = "";
        error = "";

        if (backups.ValueKind != JsonValueKind.Object)
        {
            error = "Backup settings must be an object.";
            return false;
        }

        foreach (var property in backups.EnumerateObject())
        {
            switch (property.Name)
            {
                case "directory":
                    if (!TryReadPath(
                        property.Value,
                        property.Name,
                        LocalPathPolicy.TryNormalizeLocalDirectoryPath,
                        out var directory,
                        out error))
                    {
                        return false;
                    }

                    config.Directory = directory;
                    changed.Add(property.Name);
                    break;
                case "hourlyEnabled":
                    if (!TryReadBool(property.Value, "backups.hourlyEnabled", out var hourlyEnabled, out error))
                    {
                        return false;
                    }

                    config.HourlyEnabled = hourlyEnabled;
                    changed.Add(property.Name);
                    break;
                case "dailyEnabled":
                    if (!TryReadBool(property.Value, "backups.dailyEnabled", out var dailyEnabled, out error))
                    {
                        return false;
                    }

                    config.DailyEnabled = dailyEnabled;
                    changed.Add(property.Name);
                    break;
                case "hourlyMinute":
                    if (!property.Value.TryGetInt32(out var hourlyMinute) ||
                        hourlyMinute < 0 ||
                        hourlyMinute > 59)
                    {
                        error = "backups.hourlyMinute must be between 0 and 59.";
                        return false;
                    }

                    config.HourlyMinute = hourlyMinute;
                    changed.Add(property.Name);
                    break;
                case "dailyTimeOfDay":
                    if (!TryReadTimeOfDay(property.Value, "backups.dailyTimeOfDay", out var dailyTimeOfDay, out error))
                    {
                        return false;
                    }

                    config.DailyTimeOfDay = dailyTimeOfDay;
                    changed.Add(property.Name);
                    break;
                case "timeZoneId":
                    if (!TryReadTimeZoneId(property.Value, "backups.timeZoneId", out var timeZoneId, out error))
                    {
                        return false;
                    }

                    config.TimeZoneId = timeZoneId;
                    changed.Add(property.Name);
                    break;
                default:
                    error = $"Unsupported backup setting: {property.Name}.";
                    return false;
            }
        }

        target = string.Join(",", changed.Select(name => "backups." + name));
        return true;
    }

    private static bool TryReadBool(JsonElement value, string name, out bool result, out string error)
    {
        result = false;
        error = "";
        if (value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            error = $"{name} must be a boolean.";
            return false;
        }

        result = value.GetBoolean();
        return true;
    }

    private static bool TryReadTimeOfDay(JsonElement value, string name, out string timeOfDay, out string error)
    {
        timeOfDay = "";
        error = "";
        if (value.ValueKind != JsonValueKind.String)
        {
            error = $"{name} must be a string.";
            return false;
        }

        timeOfDay = value.GetString() ?? "";
        if (!TimeSpan.TryParseExact(timeOfDay, "hh\\:mm", CultureInfo.InvariantCulture, out _))
        {
            error = $"{name} must use HH:mm format.";
            return false;
        }

        return true;
    }

    private static bool TryReadTimeZoneId(JsonElement value, string name, out string timeZoneId, out string error)
    {
        timeZoneId = "";
        error = "";
        if (value.ValueKind != JsonValueKind.String)
        {
            error = $"{name} must be a string.";
            return false;
        }

        timeZoneId = value.GetString() ?? "";
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            error = $"{name} is not a known time zone.";
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            error = $"{name} is not a valid time zone.";
            return false;
        }

        return true;
    }

    private static bool TryApplyWatchdogPatch(
        JsonElement watchdog,
        WrsmWatchdogConfig config,
        out string error,
        out IReadOnlyList<string> changed)
    {
        var changedFields = new List<string>();
        changed = changedFields;
        error = "";

        if (watchdog.ValueKind != JsonValueKind.Object)
        {
            error = "Watchdog settings must be an object.";
            return false;
        }

        foreach (var property in watchdog.EnumerateObject())
        {
            switch (property.Name)
            {
                case "enabled":
                    if (property.Value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
                    {
                        error = "watchdog.enabled must be a boolean.";
                        return false;
                    }

                    config.Enabled = property.Value.GetBoolean();
                    changedFields.Add(property.Name);
                    break;
                case "intervalSeconds":
                    if (!property.Value.TryGetInt32(out var intervalSeconds) ||
                        intervalSeconds < 5 ||
                        intervalSeconds > 3600)
                    {
                        error = "watchdog.intervalSeconds must be between 5 and 3600.";
                        return false;
                    }

                    config.IntervalSeconds = intervalSeconds;
                    changedFields.Add(property.Name);
                    break;
                default:
                    error = $"Unsupported watchdog setting: {property.Name}.";
                    return false;
            }
        }

        return true;
    }

    private delegate bool PathNormalizer(
        string value,
        string name,
        bool allowEmpty,
        out string path,
        out string error);

    private static bool TryReadPath(
        JsonElement value,
        string name,
        PathNormalizer normalize,
        out string path,
        out string error)
    {
        path = "";
        error = "";
        if (value.ValueKind != JsonValueKind.String)
        {
            error = $"{name} must be a string.";
            return false;
        }

        return normalize(value.GetString() ?? "", name, allowEmpty: true, out path, out error);
    }

    private static bool TryReadSteamAppId(JsonElement value, out string steamAppId, out string error)
    {
        steamAppId = "";
        error = "";
        if (value.ValueKind != JsonValueKind.String)
        {
            error = "steamAppId must be a string.";
            return false;
        }

        steamAppId = value.GetString() ?? "";
        if (string.IsNullOrWhiteSpace(steamAppId) || steamAppId.Any(character => !char.IsAsciiDigit(character)))
        {
            error = "steamAppId must contain only digits.";
            return false;
        }

        return true;
    }
}

public sealed record SettingsPathPickerRequest(string Kind);

public sealed record SettingsPathPickerResponse(string Path);
