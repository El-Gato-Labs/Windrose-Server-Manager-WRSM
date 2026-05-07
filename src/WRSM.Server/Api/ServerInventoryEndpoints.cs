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

            if (!inventory.ActivateServer(id))
            {
                return Results.NotFound(new { error = "Server was not found." });
            }

            await configStore.SaveAsync(config, ct);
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

            if (!TryValidateRegistration(request, config, out var normalizedInstallDir, out var mode, out var validationError))
            {
                return Results.BadRequest(new { error = validationError });
            }

            if (mode == ServerRegistrationMode.Adopt && !Directory.Exists(normalizedInstallDir))
            {
                return Results.Json(new { error = "Install folder does not exist." }, statusCode: StatusCodes.Status409Conflict);
            }

            if (mode == ServerRegistrationMode.Install)
            {
                Directory.CreateDirectory(normalizedInstallDir);
            }

            var result = inventory.RegisterServer(request.Name ?? "", normalizedInstallDir, activate: request.Activate || mode == ServerRegistrationMode.Install, out var server);
            if (result == ServerRegistrationResult.Duplicate || server is null)
            {
                return Results.Json(new { error = "A server is already registered for this folder." }, statusCode: StatusCodes.Status409Conflict);
            }

            await configStore.SaveAsync(config, ct);
            await audit.AppendAsync(
                new AuditEntry(DateTimeOffset.UtcNow, session.UserName, $"servers.{mode.ToString().ToLowerInvariant()}", server.Id, true, normalizedInstallDir, 0),
                ct);

            ServerOperationSnapshot? operation = null;
            if (mode == ServerRegistrationMode.Install)
            {
                operation = await operations.UpdateWhileStoppedAsync(session.UserName, startAfterUpdate: false, ct);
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

            if (!inventory.SetAutoStart(id, request.Enabled))
            {
                return Results.NotFound(new { error = "Server was not found." });
            }

            await configStore.SaveAsync(config, ct);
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

            var result = await inventory.RemoveServerAsync(id, ct);
            if (result == ServerRemovalResult.NotFound)
            {
                return Results.NotFound(new { error = "Server was not found." });
            }

            if (result == ServerRemovalResult.ActiveServerRunning)
            {
                return Results.Json(new { error = "Stop the active server before removing it from WRSM." }, statusCode: StatusCodes.Status409Conflict);
            }

            await configStore.SaveAsync(config, ct);
            await audit.AppendAsync(new AuditEntry(DateTimeOffset.UtcNow, session.UserName, "servers.remove", id, true, "removed from WRSM", 0), ct);
            return Results.Ok(await inventory.GetInventoryAsync(ct));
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

    private static bool TryValidateInstallPath(string? installDir, out string normalized, out string error)
    {
        normalized = "";
        error = "";
        if (string.IsNullOrWhiteSpace(installDir))
        {
            error = "Install folder is required.";
            return false;
        }

        var trimmed = installDir.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            error = "UNC paths are not supported for managed servers.";
            return false;
        }

        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            error = "Install folder contains invalid path characters.";
            return false;
        }

        try
        {
            normalized = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "Install folder is not a valid local path.";
            return false;
        }

        if (!Path.IsPathFullyQualified(normalized))
        {
            error = "Install folder must be an absolute local path.";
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

        if (string.Equals(Path.GetPathRoot(normalized)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalized, StringComparison.OrdinalIgnoreCase))
        {
            error = "Install folder cannot be a drive root.";
            return false;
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
