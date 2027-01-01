using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class ServerInventoryEndpoints
{
    public static void MapServerInventoryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/servers", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerInventoryService inventory,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await inventory.GetInventoryAsync(ct));
        });

        app.MapGet("/api/v1/server/metrics", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerMetricsService metrics,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await metrics.GetMetricsAsync(ct));
        });

        app.MapPost("/api/v1/servers/{id}/activate", async (
            string id,
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerInventoryService inventory,
            IWindroseMapGenerationCoordinator mapGeneration,
            ServerOperationStore operationStore,
            IServiceProvider services,
            AuditLog audit,
            ILogger<ServerInventoryService> logger,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var configStore = services.GetService<WrsmConfigStore>();
            if (configStore is null)
            {
                return Results.Json(new { error = "Server inventory persistence is not configured." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            using (await inventory.AcquireConfigGateAsync(ct))
            {
                if (inventory.FindServer(id) is null)
                {
                    return Results.NotFound(new { error = "Server was not found." });
                }

                var switchBlocked = await RejectSwitchAsync(inventory, id, operationHeldByCaller: false, ct);
                if (switchBlocked is not null)
                {
                    return switchBlocked;
                }

                // The selection is saved before it is applied: a failed save must not leave WRSM on a server that
                // would revert at the next start. The live config only changes once the save is on disk.
                var staged = inventory.StageActivation(id);
                if (staged is null)
                {
                    return Results.NotFound(new { error = "Server was not found." });
                }

                // Selecting the server that is already selected moves nothing, so it needs neither the slot nor the checks.
                var isSwitch = !string.Equals(inventory.GetActiveServer()?.Id, id, StringComparison.Ordinal);
                var refusal = await CommitStagedChangeAsync(
                    new StagedChange(
                        staged,
                        "The server selection could not be saved; the active server was not changed.",
                        NeedsSlot: isSwitch,
                        SlotUnavailable: () => SwitchBlockedResponse(inventory.GetActiveServer()),
                        Recheck: () => isSwitch
                            ? RejectSwitchAsync(inventory, id, operationHeldByCaller: true, CancellationToken.None)
                            : Task.FromResult<IResult?>(null),
                        Apply: () =>
                        {
                            inventory.ActivateServer(id);
                            return null;
                        },
                        AppliedMessage: "Active server changed."),
                    configStore,
                    config,
                    operationStore,
                    session.UserName,
                    logger,
                    ct);
                if (refusal is not null)
                {
                    return refusal;
                }
            }

            await audit.AppendAsync(new AuditEntry(DateTimeOffset.UtcNow, session.UserName, "servers.activate", id, true, "activated", 0), ct);
            await mapGeneration.EnsureSelectedServerMapAsync(session.UserName, "servers.activate", ct);
            return Results.Ok(await inventory.GetInventoryAsync(ct));
        });

        app.MapPost("/api/v1/servers", async (
            ServerRegistrationRequest request,
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerInventoryService inventory,
            ServerOperationsService operations,
            ServerOperationStore operationStore,
            IServiceProvider services,
            IHostApplicationLifetime lifetime,
            AuditLog audit,
            ILogger<ServerInventoryService> logger,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var configStore = services.GetService<WrsmConfigStore>();
            if (configStore is null)
            {
                return Results.Json(new { error = "Server inventory persistence is not configured." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (!TryValidateRegistration(request, config, out var normalizedInstallDir, out var mode, out var validationError))
            {
                return Results.BadRequest(new { error = validationError });
            }

            if (mode == ServerRegistrationMode.Adopt && !Directory.Exists(normalizedInstallDir))
            {
                return Results.Json(new { error = "Install folder does not exist." }, statusCode: StatusCodes.Status409Conflict);
            }

            // Installing always activates the new server, so it is a switch just like activate=true.
            var activate = request.Activate || mode == ServerRegistrationMode.Install;
            WrsmManagedServerConfig server;
            using (await inventory.AcquireConfigGateAsync(ct))
            {
                if (activate)
                {
                    var switchBlocked = await RejectSwitchAsync(inventory, targetServerId: null, operationHeldByCaller: false, ct);
                    if (switchBlocked is not null)
                    {
                        return switchBlocked;
                    }
                }

                // Like a selection change, the registration is saved before it is applied, so a failed save leaves the
                // live config as it was.
                var staged = inventory.StageRegistration(request.Name ?? "", normalizedInstallDir, activate);
                if (staged.Result == ServerRegistrationResult.Duplicate || staged.Config is null || staged.Server is null)
                {
                    return DuplicateServerResponse();
                }

                var createdDirectory = false;
                var committed = false;
                try
                {
                    if (mode == ServerRegistrationMode.Install)
                    {
                        createdDirectory = !Directory.Exists(normalizedInstallDir);
                        Directory.CreateDirectory(normalizedInstallDir);
                    }

                    var changesSelection = inventory.RegistrationChangesSelection(staged);
                    var refusal = await CommitStagedChangeAsync(
                        new StagedChange(
                            staged.Config,
                            "The server could not be saved; it was not registered.",
                            NeedsSlot: changesSelection,
                            SlotUnavailable: () => SwitchBlockedResponse(inventory.GetActiveServer()),
                            Recheck: () => changesSelection
                                ? RejectSwitchAsync(inventory, targetServerId: null, operationHeldByCaller: true, CancellationToken.None)
                                : Task.FromResult<IResult?>(null),
                            Apply: () => inventory.CommitRegistration(staged) == ServerRegistrationResult.Duplicate
                                ? DuplicateServerResponse()
                                : null,
                            AppliedMessage: "Server registered."),
                        configStore,
                        config,
                        operationStore,
                        session.UserName,
                        logger,
                        ct);
                    if (refusal is not null)
                    {
                        return refusal;
                    }

                    committed = true;
                }
                finally
                {
                    if (!committed && createdDirectory)
                    {
                        TryRemoveEmptyDirectory(normalizedInstallDir);
                    }
                }

                server = staged.Server;
            }

            await audit.AppendAsync(
                new AuditEntry(DateTimeOffset.UtcNow, session.UserName, $"servers.{mode.ToString().ToLowerInvariant()}", server.Id, true, normalizedInstallDir, 0),
                ct);

            ServerOperationSnapshot? operation = null;
            if (mode == ServerRegistrationMode.Install)
            {
                // The install is already registered, so it must run to completion even if this request is dropped;
                // only the application shutting down cancels it. It is its own operation and takes its own slot: the
                // configuration slot is not held across the SteamCMD download.
                operation = await operations.UpdateWhileStoppedAsync(session.UserName, startAfterUpdate: false, lifetime.ApplicationStopping);
            }

            return Results.Ok(new ServerRegistrationResponse(await inventory.GetInventoryAsync(ct), operation));
        });

        app.MapPost("/api/v1/servers/folder-picker", async (
            FolderPickerRequest request,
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

            if (!Enum.TryParse<ServerRegistrationMode>(request.Mode, ignoreCase: true, out var mode) ||
                (mode != ServerRegistrationMode.Adopt && mode != ServerRegistrationMode.Install))
            {
                return Results.BadRequest(new { error = "Folder picker mode must be adopt or install." });
            }

            var title = mode == ServerRegistrationMode.Install
                ? "Choose Windrose install location"
                : "Choose existing Windrose install folder";
            var result = await picker.PickFolderAsync(title, ct);
            if (!result.Success || string.IsNullOrWhiteSpace(result.Path))
            {
                return Results.Json(new { error = result.Message }, statusCode: StatusCodes.Status409Conflict);
            }

            if (!TryValidateInstallPath(result.Path, out var normalized, out var error))
            {
                return Results.BadRequest(new { error });
            }

            return Results.Ok(new FolderPickerResponse(normalized));
        });

        app.MapPut("/api/v1/servers/{id}/autostart", async (
            string id,
            ServerAutoStartRequest request,
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerInventoryService inventory,
            IServiceProvider services,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var configStore = services.GetService<WrsmConfigStore>();
            if (configStore is null)
            {
                return Results.Json(new { error = "Server inventory persistence is not configured." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            using (await inventory.AcquireConfigGateAsync(ct))
            {
                if (!inventory.SetAutoStart(id, request.Enabled))
                {
                    return Results.NotFound(new { error = "Server was not found." });
                }

                await configStore.SaveAsync(config, ct);
            }

            await audit.AppendAsync(new AuditEntry(DateTimeOffset.UtcNow, session.UserName, "servers.autostart", id, true, request.Enabled ? "enabled" : "disabled", 0), ct);
            return Results.Ok(await inventory.GetInventoryAsync(ct));
        });

        app.MapPost("/api/v1/servers/{id}/open-folder", async (
            string id,
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerInventoryService inventory,
            IServerFolderOpener opener,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var server = inventory.FindServer(id);
            if (server is null)
            {
                return Results.NotFound(new { error = "Server was not found." });
            }

            if (!opener.TryOpen(server.InstallDir))
            {
                return Results.Json(new { error = "Server folder could not be opened." }, statusCode: StatusCodes.Status409Conflict);
            }

            await audit.AppendAsync(new AuditEntry(DateTimeOffset.UtcNow, session.UserName, "servers.openFolder", id, true, "opened", 0), ct);
            return Results.Ok(new { success = true, message = "Server folder opened." });
        });

        app.MapDelete("/api/v1/servers/{id}", async (
            string id,
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerInventoryService inventory,
            ServerOperationStore operationStore,
            IServiceProvider services,
            AuditLog audit,
            ILogger<ServerInventoryService> logger,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var configStore = services.GetService<WrsmConfigStore>();
            if (configStore is null)
            {
                return Results.Json(new { error = "Server inventory persistence is not configured." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            using (await inventory.AcquireConfigGateAsync(ct))
            {
                var blocked = await inventory.CheckRemovalAsync(id, operationHeldByCaller: false, ct);
                if (blocked is { } reason)
                {
                    return RemovalRefusal(reason);
                }

                var staged = inventory.StageRemoval(id);
                if (staged is null)
                {
                    return Results.NotFound(new { error = "Server was not found." });
                }

                // Removing a server can re-point the selection, so it takes the configuration slot like a switch does.
                var refusal = await CommitStagedChangeAsync(
                    new StagedChange(
                        staged,
                        "The server could not be removed because the change could not be saved.",
                        NeedsSlot: true,
                        SlotUnavailable: () => Results.Json(
                            new { error = ConfigWriteGuard.OperationInProgressMessage },
                            statusCode: StatusCodes.Status409Conflict),
                        Recheck: async () =>
                        {
                            var recheck = await inventory.CheckRemovalAsync(id, operationHeldByCaller: true, CancellationToken.None);
                            return recheck is { } again ? RemovalRefusal(again) : null;
                        },
                        Apply: () =>
                        {
                            inventory.RemoveServer(id);
                            return null;
                        },
                        AppliedMessage: "Server removed."),
                    configStore,
                    config,
                    operationStore,
                    session.UserName,
                    logger,
                    ct);
                if (refusal is not null)
                {
                    return refusal;
                }
            }

            await audit.AppendAsync(new AuditEntry(DateTimeOffset.UtcNow, session.UserName, "servers.remove", id, true, "removed from WRSM", 0), ct);
            return Results.Ok(await inventory.GetInventoryAsync(ct));
        });
    }

    public const string SwitchStateUnknownMessage =
        "Could not confirm the server is stopped; the selected server was not changed.";

    public const string RemoveStateUnknownMessage =
        "Could not confirm the server is stopped; the server was not removed.";

    private const string StateProbeFailedMessage =
        "Could not determine whether the server is running; the server list was not changed.";

    // A change that was prepared on a copy of the config. Staged is saved first; then, holding the operation slot when
    // NeedsSlot is set, Recheck confirms that nothing changed while the save was in progress and Apply puts the change
    // into the live config. Recheck and Apply return the response to send when the change must not go through.
    private sealed record StagedChange(
        WrsmConfig Staged,
        string SaveFailedMessage,
        bool NeedsSlot,
        Func<IResult> SlotUnavailable,
        Func<Task<IResult?>> Recheck,
        Func<IResult?> Apply,
        string AppliedMessage);

    // Returns null when the change was saved and applied, otherwise the response to send. The live config only changes
    // in Apply; whenever the staged copy reached the disk and was then not applied (a refusal, a failure, a request that
    // was dropped), the file is put back to match the live config.
    private static async Task<IResult?> CommitStagedChangeAsync(
        StagedChange change,
        WrsmConfigStore configStore,
        WrsmConfig live,
        ServerOperationStore operationStore,
        string actor,
        ILogger logger,
        CancellationToken requestAborted)
    {
        try
        {
            await configStore.SaveAsync(change.Staged, requestAborted);
        }
        catch (OperationCanceledException)
        {
            // The write may or may not have reached the disk.
            await RestoreSavedConfigAsync(configStore, live, logger);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The server list could not be saved.");
            return Results.Json(new { error = change.SaveFailedMessage }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // The save took time: a server may have started or an operation begun since the first check. From here on the
        // request no longer follows the client: it is not aborted halfway between the file and the live config.
        var maintenanceMode = operationStore.GetState().MaintenanceMode;
        ServerOperationSnapshot? slot = null;
        var applied = false;
        try
        {
            if (change.NeedsSlot)
            {
                if (!operationStore.TryBeginOperation(ServerOperationKind.ConfigChange, actor, out var begun))
                {
                    return change.SlotUnavailable();
                }

                slot = begun;
            }

            var refusal = await change.Recheck() ?? change.Apply();
            if (refusal is not null)
            {
                return refusal;
            }

            applied = true;
            return null;
        }
        finally
        {
            if (slot is not null)
            {
                operationStore.CompleteOperation(
                    slot.Id,
                    applied,
                    applied ? change.AppliedMessage : "The config change was not applied.",
                    maintenanceMode);
            }

            if (!applied)
            {
                await RestoreSavedConfigAsync(configStore, live, logger);
            }
        }
    }

    // Puts the live (unchanged) config back on disk after a staged change was saved and then not applied, so the file
    // and the running app agree. A failure here leaves the file ahead of the app until the next save, and must not
    // replace the error that is already being reported.
    private static async Task RestoreSavedConfigAsync(WrsmConfigStore configStore, WrsmConfig config, ILogger logger)
    {
        try
        {
            await configStore.SaveAsync(config, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The saved server list could not be put back; the config file is ahead of the running app until the next save.");
        }
    }

    // Windrose allows one dedicated server per PC and WRSM automation (Auto Restart, scheduled restart, backups)
    // follows the selected server, so the selection cannot move while an operation runs or the server is anything but
    // known to be stopped (Running, Starting and Stopping are busy; Unknown is a server that cannot be told apart from a
    // stopped one, such as one running under another account).
    private static async Task<IResult?> RejectSwitchAsync(
        ServerInventoryService inventory,
        string? targetServerId,
        bool operationHeldByCaller,
        CancellationToken cancellationToken)
    {
        var active = inventory.GetActiveServer();
        if (targetServerId is not null &&
            active is not null &&
            string.Equals(active.Id, targetServerId, StringComparison.Ordinal))
        {
            return null;
        }

        var block = await inventory.CheckActiveServerIdleAsync(operationHeldByCaller, cancellationToken);
        return block switch
        {
            ServerChangeBlock.None => null,
            ServerChangeBlock.StateUnknown => Results.Json(
                new { error = SwitchStateUnknownMessage },
                statusCode: StatusCodes.Status409Conflict),
            ServerChangeBlock.ProbeFailed => Results.Json(
                new { error = StateProbeFailedMessage },
                statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => SwitchBlockedResponse(active)
        };
    }

    private static IResult SwitchBlockedResponse(WrsmManagedServerConfig? active)
    {
        var name = string.IsNullOrWhiteSpace(active?.Name) ? "the running server" : active.Name;
        return Results.Json(
            new
            {
                error = $"Stop {name} before switching servers. " +
                    "Windrose runs one dedicated server per PC, and WRSM automation follows the selected server."
            },
            statusCode: StatusCodes.Status409Conflict);
    }

    private static IResult RemovalRefusal(ServerRemovalResult result)
    {
        return result switch
        {
            ServerRemovalResult.NotFound => Results.NotFound(new { error = "Server was not found." }),
            ServerRemovalResult.ActiveServerRunning => Results.Json(
                new { error = "Stop the active server before removing it from WRSM." },
                statusCode: StatusCodes.Status409Conflict),
            ServerRemovalResult.ActiveServerStateUnknown => Results.Json(
                new { error = RemoveStateUnknownMessage },
                statusCode: StatusCodes.Status409Conflict),
            ServerRemovalResult.StateProbeFailed => Results.Json(
                new { error = StateProbeFailedMessage },
                statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.Json(
                new { error = ConfigWriteGuard.OperationInProgressMessage },
                statusCode: StatusCodes.Status409Conflict)
        };
    }

    private static IResult DuplicateServerResponse()
    {
        return Results.Json(
            new { error = "A server is already registered for this folder." },
            statusCode: StatusCodes.Status409Conflict);
    }

    // Best effort: the folder was created for an install that did not go through, and only an empty one is removed.
    private static void TryRemoveEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left in place; it is empty.
        }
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

    private static bool TryValidateRegistration(
        ServerRegistrationRequest request,
        WrsmConfig config,
        out string normalizedInstallDir,
        out ServerRegistrationMode mode,
        out string error)
    {
        normalizedInstallDir = "";
        error = "";
        mode = ServerRegistrationMode.Adopt;
        if (!Enum.TryParse(request.Mode, ignoreCase: true, out mode) ||
            (mode != ServerRegistrationMode.Adopt && mode != ServerRegistrationMode.Install))
        {
            error = "Server registration mode must be adopt or install.";
            return false;
        }

        if (!TryValidateInstallPath(request.InstallDir, out normalizedInstallDir, out error))
        {
            return false;
        }

        return true;
    }

    // An install folder is a plain local drive path. UNC shares, device and extended-length spellings
    // (\\?\, \\.\, \??\), reserved device names, alternate data streams and links that point elsewhere would
    // all let the folder resolve somewhere other than the path that was validated.
    internal static bool TryValidateInstallPath(string? installDir, out string normalized, out string error)
    {
        if (ValidateInstallPath(installDir, out normalized, out error))
        {
            return true;
        }

        normalized = "";
        return false;
    }

    private static bool ValidateInstallPath(string? installDir, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        if (string.IsNullOrWhiteSpace(installDir))
        {
            error = "Install folder is required.";
            return false;
        }

        var trimmed = installDir.Trim();
        if (IsDevicePathPrefix(trimmed))
        {
            error = "Device and extended-length paths are not supported for managed servers.";
            return false;
        }

        if (StartsWithTwoSeparators(trimmed))
        {
            error = "UNC paths are not supported for managed servers.";
            return false;
        }

        // Path.GetInvalidPathChars lists only '|' and control characters on .NET for Windows; the other characters
        // Windows reserves for file names are rejected here too.
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || trimmed.IndexOfAny(['"', '<', '>', '*', '?']) >= 0)
        {
            error = "Install folder contains invalid path characters.";
            return false;
        }

        if (ContainsColonBeyondDriveLetter(trimmed))
        {
            error = "Install folder cannot contain ':' except after the drive letter.";
            return false;
        }

        // A relative or drive-relative path would be resolved against whatever folder WRSM happens to run from.
        if (!Path.IsPathFullyQualified(trimmed))
        {
            error = "Install folder must be an absolute local path.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "Install folder is not a valid local path.";
            return false;
        }

        // Normalization can turn a reserved device name (C:\CON) into a device path, so the forms are checked
        // again on the result.
        if (IsDevicePathPrefix(fullPath) ||
            StartsWithTwoSeparators(fullPath) ||
            ContainsColonBeyondDriveLetter(fullPath))
        {
            error = "Install folder is not a valid local path.";
            return false;
        }

        normalized = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = (Path.GetPathRoot(fullPath) ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(root, normalized, StringComparison.OrdinalIgnoreCase))
        {
            error = "Install folder cannot be a drive root.";
            return false;
        }

        var programFiles = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        }.Where(path => !string.IsNullOrWhiteSpace(path));
        var normalizedPath = normalized;
        if (programFiles.Any(path => normalizedPath.StartsWith(path, StringComparison.OrdinalIgnoreCase)))
        {
            error = "Install folder cannot be under Program Files.";
            return false;
        }

        return TryEnsureNoReparsePoint(normalized, out error);
    }

    private static bool IsSeparator(char value)
    {
        return value is '\\' or '/';
    }

    private static bool StartsWithTwoSeparators(string path)
    {
        return path.Length >= 2 && IsSeparator(path[0]) && IsSeparator(path[1]);
    }

    // \\?\ and \\.\ (and their forward-slash spellings) address the Win32 device namespace; \??\ is the NT form.
    private static bool IsDevicePathPrefix(string path)
    {
        if (path.Length >= 4 &&
            IsSeparator(path[0]) &&
            IsSeparator(path[1]) &&
            path[2] is '?' or '.' &&
            IsSeparator(path[3]))
        {
            return true;
        }

        return path.Length >= 4 &&
            IsSeparator(path[0]) &&
            path[1] == '?' &&
            path[2] == '?' &&
            IsSeparator(path[3]);
    }

    // The only colon a local path may contain is the one after the drive letter; any other introduces an NTFS
    // alternate data stream or a device designator.
    private static bool ContainsColonBeyondDriveLetter(string path)
    {
        for (var index = 0; index < path.Length; index++)
        {
            if (path[index] == ':' && !(index == 1 && char.IsAsciiLetter(path[0])))
            {
                return true;
            }
        }

        return false;
    }

    // Walks the folder and every existing ancestor below the volume root. A symbolic link or junction there means
    // the files live somewhere other than the path suggests (and where process ownership and backups look).
    private static bool TryEnsureNoReparsePoint(string fullPath, out string error)
    {
        error = "";
        var root = Path.GetPathRoot(fullPath) ?? "";
        for (var current = fullPath;
             !string.IsNullOrEmpty(current) && current.Length > root.Length;
             current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Not created yet (a new install location); only parts that exist can be links.
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                error = "Install folder could not be inspected for symbolic links or junctions.";
                return false;
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                error = "Install folder cannot be, or be inside, a symbolic link or junction.";
                return false;
            }
        }

        return true;
    }
}

public sealed record ServerAutoStartRequest(bool Enabled);

public sealed record ServerRegistrationRequest(string? Name, string? InstallDir, string Mode, bool Activate);

public sealed record ServerRegistrationResponse(ServerInventorySnapshot Inventory, ServerOperationSnapshot? Operation);

public sealed record FolderPickerRequest(string Mode);

public sealed record FolderPickerResponse(string Path);

public enum ServerRegistrationMode
{
    Adopt,
    Install
}
