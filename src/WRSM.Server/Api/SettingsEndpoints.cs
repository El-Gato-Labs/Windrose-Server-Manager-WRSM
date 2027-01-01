using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WRSM.Server.Audit;
using WRSM.Server.Backups;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class SettingsEndpoints
{
    private const string ServerDescriptionFileName = "ServerDescription.json";

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    // The installed time zones do not change while WRSM runs, and reading them is not free.
    private static readonly Lazy<IReadOnlyList<TimeZoneOption>> TimeZones = new(() =>
        TimeZoneInfo.GetSystemTimeZones()
            .Select(static zone => new TimeZoneOption(zone.Id, zone.DisplayName))
            .ToArray());

    public static void MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/settings", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            CapabilityService capabilities,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await CreateSettingsResponseAsync(config, capabilities, ct));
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
            IServerProcessManager processes,
            RestoreRecoveryService recovery,
            ConfigFileBackupStore configBackups,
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

            // Everything is validated and planned before any file is touched. This pass only validates, on a throwaway
            // copy: the copy that is saved is made below, once nothing can switch the selected server any more.
            if (!TryApplySettingsPatch(request, CopyConfig(config), out var target, out var gameServerPatch, out _, out var validationError))
            {
                return Results.BadRequest(new { error = validationError });
            }

            // A first, read-only look decides whether the request touches game files at all: a patch that repeats what is
            // on disk, or has no game server section, never needs the server stopped.
            var requested = SelectedServer.Capture(config);
            var preview = gameServerPatch is not null ? PlanServerIdentityChange(config, gameServerPatch) : ServerIdentityPlan.Unchanged;
            if (preview.Failure is not null)
            {
                return preview.Failure;
            }

            // The game rewrites these files on shutdown, which would silently discard the edit. The check and the slot
            // come first; the plan that is written is made again below, from the files as they are under the lease.
            using var lease = preview.Change is not null
                ? await ConfigWriteGuard.AcquireAsync(
                    processes,
                    operationStore,
                    recovery,
                    ConfigWriteGuard.StopBeforeConfigChangeMessage("server identity settings"),
                    session.UserName,
                    ct)
                : ConfigWriteLease.None;
            if (lease.Refusal is not null)
            {
                return lease.Refusal;
            }

            // The guard awaited the process probe, and a server switch can complete in that gap. The game-file edits were
            // written for the server that was selected when the request arrived; applying them to the files of the
            // server selected now would change the wrong install, so the admin reloads instead.
            if (preview.Change is not null && SelectedServer.Capture(config) != requested)
            {
                lease.Fail(WorldEndpoints.ServerChangedMessage);
                return Results.Conflict(new { error = WorldEndpoints.ServerChangedMessage });
            }

            // Copying the configuration now, with the slot held, means what is saved and applied is the configuration as
            // it is at this moment, not as it was before the probe.
            var candidate = CopyConfig(config);
            if (!TryApplySettingsPatch(request, candidate, out target, out gameServerPatch, out var sections, out validationError))
            {
                return Results.BadRequest(new { error = validationError });
            }

            ServerIdentityChange? identity = null;
            if (preview.Change is not null)
            {
                var plan = PlanServerIdentityChange(config, gameServerPatch!);
                if (plan.Failure is not null)
                {
                    return plan.Failure;
                }

                identity = plan.Change;
            }

            if (identity is not null)
            {
                var backupFailure = await BackUpServerIdentityFilesAsync(configBackups, requested.ServerId, identity, ct);
                if (backupFailure is not null)
                {
                    return backupFailure;
                }
            }

            try
            {
                await configStore.SaveAsync(candidate, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.Json(
                    new { error = "Settings could not be saved." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var watchdogEnabledChanged = candidate.Operations.Watchdog.Enabled != config.Operations.Watchdog.Enabled;
            if (identity is not null)
            {
                var writeFailure = await WriteServerIdentityFilesAsync(identity);
                if (writeFailure is not null)
                {
                    var revertedConfig = await TryRevertSavedConfigAsync(configStore, config);
                    if (!revertedConfig)
                    {
                        // The new configuration is what is on disk now, so the live configuration follows it.
                        ApplyPatchedSections(config, candidate, sections);
                        if (watchdogEnabledChanged)
                        {
                            operationStore.SetWatchdogEnabled(config.Operations.Watchdog.Enabled);
                        }
                    }

                    var failureMessage = DescribeServerIdentityWriteFailure(writeFailure, revertedConfig);
                    lease.Fail(failureMessage);
                    await audit.AppendAsync(
                        new AuditEntry(
                            DateTimeOffset.UtcNow,
                            session.UserName,
                            "settings.update",
                            target,
                            false,
                            failureMessage,
                            0),
                        CancellationToken.None);
                    return Results.Json(
                        new { error = failureMessage },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            }

            ApplyPatchedSections(config, candidate, sections);
            // Enabling Auto Restart is the admin's explicit "resume" and clears a crash-loop suspension, so an
            // unrelated settings save must not touch it.
            if (watchdogEnabledChanged)
            {
                operationStore.SetWatchdogEnabled(config.Operations.Watchdog.Enabled);
            }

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

            return Results.Ok(await CreateSettingsResponseAsync(config, capabilities, ct));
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

    private static async Task<object> CreateSettingsResponseAsync(
        WrsmConfig config,
        CapabilityService capabilities,
        CancellationToken cancellationToken)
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
                stopTimeoutSeconds = config.Operations.StopTimeoutSeconds,
                watchdog = new
                {
                    enabled = config.Operations.Watchdog.Enabled,
                    intervalSeconds = config.Operations.Watchdog.IntervalSeconds,
                    maxRestarts = config.Operations.Watchdog.MaxRestarts,
                    restartWindowMinutes = config.Operations.Watchdog.RestartWindowMinutes,
                    registerHostedService = config.Operations.Watchdog.RegisterHostedService
                },
                scheduledRestart = new
                {
                    enabled = config.Operations.ScheduledRestart.Enabled,
                    timeOfDay = config.Operations.ScheduledRestart.TimeOfDay,
                    timeZoneId = config.Operations.ScheduledRestart.TimeZoneId,
                    effectiveTimeZoneId = TimeZoneResolver.DisplayId(config.Operations.ScheduledRestart.TimeZoneId),
                    updateFirst = config.Operations.ScheduledRestart.UpdateFirst,
                    whenPlayersOnline = config.Operations.ScheduledRestart.WhenPlayersOnline.ToString(),
                    maxPostponeMinutes = config.Operations.ScheduledRestart.MaxPostponeMinutes,
                    warningMinutes = config.Operations.ScheduledRestart.WarningMinutes,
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
                effectiveTimeZoneId = TimeZoneResolver.DisplayId(config.Backups.TimeZoneId),
                hourlyKeep = config.Backups.HourlyKeep,
                dailyKeep = config.Backups.DailyKeep,
                safetyKeep = config.Backups.SafetyKeep,
                actor = config.Backups.Actor
            },
            // The webhook URL is a credential for the channel behind it, so only its presence is reported.
            alerts = new
            {
                enabled = config.Alerts.Enabled,
                webhookConfigured = !string.IsNullOrWhiteSpace(config.Alerts.WebhookUrl),
                serverDown = config.Alerts.ServerDown,
                operationFailed = config.Alerts.OperationFailed,
                backupFailed = config.Alerts.BackupFailed,
                lowDisk = config.Alerts.LowDisk,
                updateAvailable = config.Alerts.UpdateAvailable,
                playerActivity = config.Alerts.PlayerActivity,
                lowDiskGigabytes = config.Alerts.LowDiskGigabytes
            },
            updates = new
            {
                checkEnabled = config.Updates.CheckEnabled,
                intervalHours = config.Updates.IntervalHours
            },
            hostTimeZoneId = TimeZoneInfo.Local.Id,
            timeZones = TimeZones.Value,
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
                capabilities = await capabilities.GetCapabilitiesAsync(cancellationToken)
            }
        };
    }

    private static bool TryApplySettingsPatch(
        JsonElement request,
        WrsmConfig config,
        out string target,
        out GameServerPatch? gameServerPatch,
        out PatchedSections sections,
        out string error)
    {
        target = "";
        gameServerPatch = null;
        sections = default;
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
        JsonElement? alerts = null;
        JsonElement? updates = null;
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

            if (property.Name is "alerts" or "updates")
            {
                ref var section = ref property.Name == "alerts" ? ref alerts : ref updates;
                if (section is not null)
                {
                    error = $"Duplicate {property.Name} settings are not supported.";
                    return false;
                }

                section = property.Value;
                continue;
            }

            error = $"Unsupported settings field: {property.Name}.";
            return false;
        }

        if (!hasOperations && !hasBackups && !hasGameServer && alerts is null && updates is null)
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

        var updatedAlerts = WrsmConfigStore.Clone(config.Alerts);
        if (alerts is { } alertsPatch)
        {
            if (!SettingsNotificationPatch.TryApplyAlerts(alertsPatch, updatedAlerts, out var alertsTarget, out error))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(alertsTarget))
            {
                targetParts.Add(alertsTarget);
            }
        }

        var updatedUpdates = WrsmConfigStore.Clone(config.Updates);
        if (updates is { } updatesPatch)
        {
            if (!SettingsNotificationPatch.TryApplyUpdates(updatesPatch, updatedUpdates, out var updatesTarget, out error))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(updatesTarget))
            {
                targetParts.Add(updatesTarget);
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
        config.Alerts = updatedAlerts;
        config.Updates = updatedUpdates;
        sections = new PatchedSections(hasOperations, hasBackups, alerts is not null, updates is not null);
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
        var path = WindroseWorldLocator.FindWorldDescriptionPath(config.Operations.GameDirectory, worldIslandId);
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
            value.ValueKind == JsonValueKind.Number &&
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

                    // The placeholder stands for "the password that is already set"; it is never a real password.
                    if (!string.Equals(password, WorldEndpoints.RedactedPasswordPlaceholder, StringComparison.Ordinal))
                    {
                        patch.Password = password;
                        patch.HasPassword = true;
                    }

                    changed.Add(property.Name);
                    break;
                case "maxPlayerCount":
                    if (!TryReadInt(property.Value, out var maxPlayerCount) ||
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
                    if (!TryReadInt(property.Value, out var directConnectionPort) ||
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

    // Works out, without writing anything, which game files the patch would actually change. A patch that
    // repeats the values already on disk changes nothing, so saving unrelated settings is never blocked by it.
    private static ServerIdentityPlan PlanServerIdentityChange(WrsmConfig config, GameServerPatch patch)
    {
        if (!patch.HasAnyField)
        {
            return ServerIdentityPlan.Unchanged;
        }

        if (string.IsNullOrWhiteSpace(config.Operations.GameDirectory))
        {
            return ServerIdentityPlan.Fail(Results.Conflict(new
            {
                error = "No game directory is configured for the selected server; nothing was changed."
            }));
        }

        var path = GetServerDescriptionPath(config);
        JsonObject? current = null;
        if (File.Exists(path))
        {
            try
            {
                current = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            }
            catch (JsonException)
            {
                current = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ServerIdentityPlan.Fail(Results.Json(
                    new { error = $"{ServerDescriptionFileName} could not be read; nothing was changed." },
                    statusCode: StatusCodes.Status503ServiceUnavailable));
            }

            if (current is null)
            {
                return ServerIdentityPlan.Fail(Results.Conflict(new
                {
                    error = $"{ServerDescriptionFileName} could not be read; fix or restore it before saving."
                }));
            }
        }

        var before = current?["ServerDescription_Persistent"] as JsonObject;
        var updated = current is null
            ? new JsonObject { ["Version"] = 1 }
            : (JsonObject)current.DeepClone();
        if (updated["ServerDescription_Persistent"] is not JsonObject persistent)
        {
            persistent = new JsonObject();
            updated["ServerDescription_Persistent"] = persistent;
        }

        var worldIslandId = ReadJsonString(before, "WorldIslandId");
        var changed = false;
        var renameWorldTo = (string?)null;

        if (patch.ServerName is { } serverName)
        {
            var currentName = ReadJsonString(before, "ServerName");
            // A blank ServerName shows the world name (or the folder name) in the settings form; sending that
            // back is not a rename.
            var shownName = string.IsNullOrWhiteSpace(currentName)
                ? FirstNonBlank(ReadWorldName(config, worldIslandId), DefaultServerName(config))
                : currentName;
            var unchanged = string.Equals(serverName, shownName, StringComparison.Ordinal) ||
                (string.IsNullOrWhiteSpace(serverName) && string.IsNullOrWhiteSpace(currentName));
            if (!unchanged)
            {
                persistent["ServerName"] = serverName;
                changed = true;
                if (!string.IsNullOrWhiteSpace(serverName))
                {
                    renameWorldTo = serverName;
                }
            }
        }

        if (patch.IsPasswordProtected is { } isPasswordProtected)
        {
            changed |= SetIfDifferent(persistent, before, "IsPasswordProtected", isPasswordProtected);
        }

        if (patch.HasPassword)
        {
            changed |= SetIfDifferent(persistent, before, "Password", patch.Password ?? "");
        }

        if (patch.MaxPlayerCount is { } maxPlayerCount)
        {
            changed |= SetIfDifferent(persistent, before, "MaxPlayerCount", maxPlayerCount);
        }

        if (patch.Region is { } region)
        {
            changed |= SetIfDifferent(persistent, before, "UserSelectedRegion", region);
        }

        if (patch.DirectConnectionPort is { } directConnectionPort)
        {
            changed |= SetIfDifferent(persistent, before, "DirectConnectionServerPort", directConnectionPort);
        }

        string? worldPath = null;
        JsonObject? updatedWorld = null;
        if (renameWorldTo is not null)
        {
            var lookup = WindroseWorldLocator.Locate(config.Operations.GameDirectory, worldIslandId);
            if (lookup.Path is not { } foundWorldPath)
            {
                return ServerIdentityPlan.Fail(Results.Conflict(new
                {
                    error = lookup.Error ?? "The world for this server could not be found; nothing was changed."
                }));
            }

            var world = ReadWorldDescription(foundWorldPath);
            if (world.Failure is not null)
            {
                return ServerIdentityPlan.Fail(world.Failure);
            }

            if (!string.Equals(ReadWorldNameFrom(world.Content!), renameWorldTo, StringComparison.Ordinal))
            {
                worldPath = foundWorldPath;
                updatedWorld = (JsonObject)world.Content!.DeepClone();
                if (updatedWorld["WorldDescription"] is not JsonObject description)
                {
                    description = new JsonObject();
                    updatedWorld["WorldDescription"] = description;
                }

                description["WorldName"] = renameWorldTo;
            }
        }

        // Creating the file counts as a change, but only when the request asked for something to be written.
        var creates = current is null;
        if (!changed && !creates && updatedWorld is null)
        {
            return ServerIdentityPlan.Unchanged;
        }

        return ServerIdentityPlan.Of(new ServerIdentityChange(
            path,
            changed || creates ? updated : null,
            current is not null,
            worldPath,
            updatedWorld));
    }

    private static bool SetIfDifferent(JsonObject persistent, JsonObject? before, string name, string value)
    {
        persistent[name] = value;
        return !string.Equals(ReadJsonString(before, name), value, StringComparison.Ordinal);
    }

    private static bool SetIfDifferent(JsonObject persistent, JsonObject? before, string name, bool value)
    {
        persistent[name] = value;
        return !(before?[name] is JsonValue current && current.TryGetValue<bool>(out var existing) && existing == value);
    }

    private static bool SetIfDifferent(JsonObject persistent, JsonObject? before, string name, int value)
    {
        persistent[name] = value;
        return !(before?[name] is JsonValue current && current.TryGetValue<int>(out var existing) && existing == value);
    }

    private static WorldDescriptionRead ReadWorldDescription(string path)
    {
        try
        {
            var content = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            return content is null
                ? new WorldDescriptionRead(null, WorldDescriptionUnreadable())
                : new WorldDescriptionRead(content, null);
        }
        catch (JsonException)
        {
            return new WorldDescriptionRead(null, WorldDescriptionUnreadable());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new WorldDescriptionRead(
                null,
                Results.Json(
                    new { error = $"{WindroseWorldLocator.WorldDescriptionFileName} could not be read; nothing was changed." },
                    statusCode: StatusCodes.Status503ServiceUnavailable));
        }
    }

    private static IResult WorldDescriptionUnreadable()
    {
        return Results.Conflict(new
        {
            error = $"{WindroseWorldLocator.WorldDescriptionFileName} could not be read; fix or restore it before saving."
        });
    }

    private static string ReadWorldNameFrom(JsonObject world)
    {
        var description = world["WorldDescription"] as JsonObject ?? world;
        return ReadJsonString(description, "WorldName");
    }

    // Copies the files that are about to change into the config backup store. Nothing is written yet, so a
    // failure here leaves everything as it was.
    private static async Task<IResult?> BackUpServerIdentityFilesAsync(
        ConfigFileBackupStore backups,
        string serverId,
        ServerIdentityChange change,
        CancellationToken cancellationToken)
    {
        var fileName = ServerDescriptionFileName;
        try
        {
            if (change.ServerDescription is not null)
            {
                change.ServerDescriptionBackup = await backups.BackupAsync(serverId, change.ServerDescriptionPath, cancellationToken);
            }

            if (change.WorldDescription is not null && change.WorldDescriptionPath is not null)
            {
                fileName = WindroseWorldLocator.WorldDescriptionFileName;
                change.WorldDescriptionBackup = await backups.BackupAsync(serverId, change.WorldDescriptionPath, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Results.Json(
                new { error = $"Could not back up {fileName} before saving; nothing was changed." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return null;
    }

    // Writes the planned game files. On failure the files already replaced are put back from their backups and
    // the failure is returned; null means everything was written.
    private static async Task<ServerIdentityWriteFailure?> WriteServerIdentityFilesAsync(ServerIdentityChange change)
    {
        var written = new List<WrittenGameFile>();
        string? failedFile = null;
        try
        {
            if (change.ServerDescription is not null)
            {
                failedFile = ServerDescriptionFileName;
                await WriteJsonFileAsync(change.ServerDescriptionPath, change.ServerDescription);
                written.Add(new WrittenGameFile(
                    ServerDescriptionFileName,
                    change.ServerDescriptionPath,
                    change.ServerDescriptionBackup,
                    change.ServerDescriptionExisted));
            }

            if (change.WorldDescription is not null && change.WorldDescriptionPath is not null)
            {
                failedFile = WindroseWorldLocator.WorldDescriptionFileName;
                await WriteJsonFileAsync(change.WorldDescriptionPath, change.WorldDescription);
                written.Add(new WrittenGameFile(
                    WindroseWorldLocator.WorldDescriptionFileName,
                    change.WorldDescriptionPath,
                    change.WorldDescriptionBackup,
                    Existed: true));
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var unrestored = new List<string>();
            foreach (var file in written)
            {
                var problem = TryRestoreGameFile(file);
                if (problem is not null)
                {
                    unrestored.Add(problem);
                }
            }

            return new ServerIdentityWriteFailure(failedFile ?? ServerDescriptionFileName, unrestored);
        }
    }

    private static async Task WriteJsonFileAsync(string path, JsonNode content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        var temp = path + ".wrsm.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, content.ToJsonString(IndentedJson));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDeleteFile(temp);
            throw;
        }
    }

    // Returns null when the file is back to its previous state, otherwise what the admin has to do by hand.
    private static string? TryRestoreGameFile(WrittenGameFile file)
    {
        try
        {
            if (file.Backup is not null)
            {
                File.Copy(file.Backup, file.Path, overwrite: true);
            }
            else if (!file.Existed)
            {
                File.Delete(file.Path);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return file.Backup is null
                ? $"delete {file.Path}"
                : $"copy {file.Backup} back over {file.Path}";
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // The WRSM settings were already saved when a game file could not be written. Saving the unchanged live
    // configuration again takes them back, so the request either applies completely or not at all.
    private static async Task<bool> TryRevertSavedConfigAsync(WrsmConfigStore configStore, WrsmConfig liveConfig)
    {
        try
        {
            await configStore.SaveAsync(CopyConfig(liveConfig), CancellationToken.None);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string DescribeServerIdentityWriteFailure(ServerIdentityWriteFailure failure, bool configReverted)
    {
        var message = $"{failure.FileName} could not be written, so the server identity settings were not saved.";
        message += failure.UnrestoredSteps.Count > 0
            ? $" A game file could not be restored automatically; to undo the change, {string.Join(" and ", failure.UnrestoredSteps)}."
            : " The game files were left as they were.";
        message += configReverted
            ? " No settings were changed."
            : " The other settings in this request were saved.";
        return message;
    }

    private static string GetServerDescriptionPath(WrsmConfig config)
    {
        return Path.Combine(config.Operations.GameDirectory, "R5", ServerDescriptionFileName);
    }

    private static string ReadJsonString(JsonObject? obj, string propertyName)
    {
        return obj is not null &&
            obj.TryGetPropertyValue(propertyName, out var node) &&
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

        public bool HasAnyField =>
            ServerName is not null ||
            IsPasswordProtected.HasValue ||
            HasPassword ||
            MaxPlayerCount.HasValue ||
            Region is not null ||
            DirectConnectionPort.HasValue;
    }

    // The game files a settings save is about to rewrite. A null ServerDescription/WorldDescription means that
    // file stays untouched.
    private sealed class ServerIdentityChange(
        string serverDescriptionPath,
        JsonObject? serverDescription,
        bool serverDescriptionExisted,
        string? worldDescriptionPath,
        JsonObject? worldDescription)
    {
        public string ServerDescriptionPath { get; } = serverDescriptionPath;

        public JsonObject? ServerDescription { get; } = serverDescription;

        public bool ServerDescriptionExisted { get; } = serverDescriptionExisted;

        public string? WorldDescriptionPath { get; } = worldDescriptionPath;

        public JsonObject? WorldDescription { get; } = worldDescription;

        public string? ServerDescriptionBackup { get; set; }

        public string? WorldDescriptionBackup { get; set; }
    }

    private sealed record ServerIdentityPlan(ServerIdentityChange? Change, IResult? Failure)
    {
        public static ServerIdentityPlan Unchanged { get; } = new(null, null);

        public static ServerIdentityPlan Of(ServerIdentityChange change) => new(change, null);

        public static ServerIdentityPlan Fail(IResult failure) => new(null, failure);
    }

    private sealed record WorldDescriptionRead(JsonObject? Content, IResult? Failure);

    private sealed record WrittenGameFile(string FileName, string Path, string? Backup, bool Existed);

    private sealed record ServerIdentityWriteFailure(string FileName, IReadOnlyList<string> UnrestoredSteps);

    // Settings writes stage changes on a deep copy so a failed validation or save never mutates live config.
    // Cloning through the config serializer keeps every persisted field, including ones this endpoint does not edit.
    private static WrsmConfig CopyConfig(WrsmConfig source)
    {
        return WrsmConfigStore.Clone(source);
    }

    // Which sections of the configuration the request patched. Only these are applied to the live configuration: the
    // rest of the copy is a snapshot, and writing it back would undo whatever changed since it was taken (a server switch
    // moves ActiveServerId, the server list and the install the operations point at).
    private readonly record struct PatchedSections(bool Operations, bool Backups, bool Alerts, bool Updates);

    private static void ApplyPatchedSections(WrsmConfig destination, WrsmConfig source, PatchedSections sections)
    {
        if (sections.Operations)
        {
            var live = destination.Operations;
            var updated = source.Operations;
            // The settings API cannot change which install these settings belong to; that always follows the live selection.
            updated.GameDirectory = live.GameDirectory;
            updated.GameLauncher = live.GameLauncher;
            updated.WindrosePlusLauncher = live.WindrosePlusLauncher;
            updated.GameProcessNames = live.GameProcessNames;
            updated.WindrosePlusProcessNames = live.WindrosePlusProcessNames;
            destination.Operations = updated;
        }

        if (sections.Backups)
        {
            destination.Backups = source.Backups;
        }

        if (sections.Alerts)
        {
            destination.Alerts = source.Alerts;
        }

        if (sections.Updates)
        {
            destination.Updates = source.Updates;
        }
    }

    private static WrsmOperationsConfig CopyOperationsConfig(WrsmOperationsConfig source)
    {
        return WrsmConfigStore.Clone(source);
    }

    private static WrsmBackupsConfig CopyBackupsConfig(WrsmBackupsConfig source)
    {
        return WrsmConfigStore.Clone(source);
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
                case "stopTimeoutSeconds":
                    if (!TryReadBoundedInt(property.Value, "operations.stopTimeoutSeconds", 10, 600, out var stopTimeoutSeconds, out error))
                    {
                        return false;
                    }

                    config.StopTimeoutSeconds = stopTimeoutSeconds;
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
                case "whenPlayersOnline":
                    if (!TryReadPlayerPolicy(property.Value, "scheduledRestart.whenPlayersOnline", out var policy, out error))
                    {
                        return false;
                    }

                    config.WhenPlayersOnline = policy;
                    changedFields.Add(property.Name);
                    break;
                case "maxPostponeMinutes":
                    if (!TryReadBoundedInt(property.Value, "scheduledRestart.maxPostponeMinutes", 0, 720, out var maxPostponeMinutes, out error))
                    {
                        return false;
                    }

                    config.MaxPostponeMinutes = maxPostponeMinutes;
                    changedFields.Add(property.Name);
                    break;
                case "warningMinutes":
                    if (!TryReadWarningMinutes(property.Value, "scheduledRestart.warningMinutes", out var warningMinutes, out error))
                    {
                        return false;
                    }

                    config.WarningMinutes = warningMinutes;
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
                    if (!TryReadBoundedInt(property.Value, "backups.hourlyMinute", 0, 59, out var hourlyMinute, out error))
                    {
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
                case "hourlyKeep":
                    if (!TryReadBoundedInt(property.Value, "backups.hourlyKeep", 0, 1000, out var hourlyKeep, out error))
                    {
                        return false;
                    }

                    config.HourlyKeep = hourlyKeep;
                    changed.Add(property.Name);
                    break;
                case "dailyKeep":
                    if (!TryReadBoundedInt(property.Value, "backups.dailyKeep", 0, 1000, out var dailyKeep, out error))
                    {
                        return false;
                    }

                    config.DailyKeep = dailyKeep;
                    changed.Add(property.Name);
                    break;
                case "safetyKeep":
                    if (!TryReadBoundedInt(property.Value, "backups.safetyKeep", 0, 1000, out var safetyKeep, out error))
                    {
                        return false;
                    }

                    config.SafetyKeep = safetyKeep;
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

    // JsonElement.TryGetInt32 throws for anything that is not a JSON number, so check the kind first.
    private static bool TryReadInt(JsonElement value, out int result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result);
    }

    private static bool TryReadBoundedInt(
        JsonElement value,
        string name,
        int min,
        int max,
        out int result,
        out string error)
    {
        error = "";
        if (!TryReadInt(value, out result) || result < min || result > max)
        {
            error = $"{name} must be between {min} and {max}.";
            return false;
        }

        return true;
    }

    private static bool TryReadPlayerPolicy(
        JsonElement value,
        string name,
        out ScheduledRestartPlayerPolicy policy,
        out string error)
    {
        policy = default;
        error = $"{name} must be Postpone, WarnThenRestart, or Force.";
        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        // Match by name only: Enum.TryParse would also accept numbers such as "1".
        var text = value.GetString()?.Trim() ?? "";
        foreach (var candidate in Enum.GetValues<ScheduledRestartPlayerPolicy>())
        {
            if (string.Equals(candidate.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                policy = candidate;
                error = "";
                return true;
            }
        }

        return false;
    }

    private static bool TryReadWarningMinutes(JsonElement value, string name, out int[] minutes, out string error)
    {
        minutes = [];
        error = $"{name} must be an array of 1 to 5 whole numbers between {RestartCountdownService.MinMinutes} and {RestartCountdownService.MaxMinutes}.";
        if (value.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parsed = new List<int>();
        foreach (var item in value.EnumerateArray())
        {
            if (!TryReadInt(item, out var entry) ||
                entry < RestartCountdownService.MinMinutes ||
                entry > RestartCountdownService.MaxMinutes)
            {
                return false;
            }

            parsed.Add(entry);
        }

        if (parsed.Count is < 1 or > 5)
        {
            return false;
        }

        if (parsed.Distinct().Count() != parsed.Count)
        {
            error = $"{name} cannot contain duplicate values.";
            return false;
        }

        minutes = parsed.OrderByDescending(static entry => entry).ToArray();
        error = "";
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

    // An empty id is valid and means "use the host's time zone".
    private static bool TryReadTimeZoneId(JsonElement value, string name, out string timeZoneId, out string error)
    {
        timeZoneId = "";
        error = "";
        if (value.ValueKind != JsonValueKind.String)
        {
            error = $"{name} must be a string.";
            return false;
        }

        timeZoneId = (value.GetString() ?? "").Trim();
        if (!TimeZoneResolver.TryResolve(timeZoneId, out _))
        {
            error = $"{name} is not a known time zone.";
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
                    if (!TryReadBoundedInt(property.Value, "watchdog.intervalSeconds", 5, 3600, out var intervalSeconds, out error))
                    {
                        return false;
                    }

                    config.IntervalSeconds = intervalSeconds;
                    changedFields.Add(property.Name);
                    break;
                case "maxRestarts":
                    if (!TryReadBoundedInt(property.Value, "watchdog.maxRestarts", 1, 20, out var maxRestarts, out error))
                    {
                        return false;
                    }

                    config.MaxRestarts = maxRestarts;
                    changedFields.Add(property.Name);
                    break;
                case "restartWindowMinutes":
                    if (!TryReadBoundedInt(property.Value, "watchdog.restartWindowMinutes", 1, 240, out var restartWindowMinutes, out error))
                    {
                        return false;
                    }

                    config.RestartWindowMinutes = restartWindowMinutes;
                    changedFields.Add(property.Name);
                    break;
                default:
                    error = $"Unsupported watchdog setting: {property.Name}.";
                    return false;
            }
        }

        // Restarts are at least one check apart. When the allowed number of them does not fit in the window, the limit can
        // never be reached and a server that crashes on start is restarted for ever.
        if (changedFields.Any(static name => name is not "enabled") &&
            (long)config.IntervalSeconds * config.MaxRestarts >= config.RestartWindowMinutes * 60L)
        {
            error = "The restart window is too short for the restart limit to be reached. Use a longer window, a shorter check interval or fewer restarts.";
            return false;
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

public sealed record TimeZoneOption(string Id, string DisplayName);
