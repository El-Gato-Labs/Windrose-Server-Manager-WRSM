using WRSM.Server.Audit;
using WRSM.Server.Operations;
using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class ServerOperationEndpoints
{
    public static void MapServerOperationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/server/state", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IServerProcessManager processes,
            ServerOperationStore store,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            // The stored snapshots are only as fresh as the last probe, so read live process state first.
            await ServerProcessProbe.RefreshAsync(processes, store, ct);
            return Results.Ok(CreateSanitizedStateResponse(store.GetState()));
        });

        app.MapPost("/api/v1/server/start", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationsService service,
            IHostApplicationLifetime lifetime) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var identity = ServerIdentityGuard.TryRead(http, out var expectedServerId);
            if (identity is not null)
            {
                return identity;
            }

            // Operations outlive the request that started them (a closed tab must not abort a stop half way);
            // only the application shutting down cancels them.
            return await RunOperationAsync(() => service.StartAsync(session.UserName, lifetime.ApplicationStopping, expectedServerId));
        });

        app.MapPost("/api/v1/server/stop", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationsService service,
            IHostApplicationLifetime lifetime) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var identity = ServerIdentityGuard.TryRead(http, out var expectedServerId);
            if (identity is not null)
            {
                return identity;
            }

            return await RunOperationAsync(() => service.StopAsync(session.UserName, lifetime.ApplicationStopping, expectedServerId));
        });

        app.MapPost("/api/v1/server/restart", async (
            HttpContext http,
            RestartRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationsService service,
            IHostApplicationLifetime lifetime) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var identity = ServerIdentityGuard.TryRead(http, out var expectedServerId);
            if (identity is not null)
            {
                return identity;
            }

            return await RunOperationAsync(() => service.RestartAsync(session.UserName, request.UpdateFirst, lifetime.ApplicationStopping, expectedServerId));
        });

        app.MapPost("/api/v1/server/update", async (
            HttpContext http,
            UpdateRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationsService service,
            IHostApplicationLifetime lifetime) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var identity = ServerIdentityGuard.TryRead(http, out var expectedServerId);
            if (identity is not null)
            {
                return identity;
            }

            return await RunOperationAsync(() => service.UpdateWhileStoppedAsync(session.UserName, request.StartAfterUpdate, lifetime.ApplicationStopping, expectedServerId));
        });

        app.MapGet("/api/v1/server/operation/log", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationStore store) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(store.GetState().OperationLog.Select(LogResponseSanitizer.SanitizeText));
        });

        app.MapGet("/api/v1/server/watchdog", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationStore store) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(CreateWatchdogResponse(store.GetState()));
        });

        app.MapPut("/api/v1/server/watchdog", async (
            HttpContext http,
            WatchdogRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationStore store,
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
                return Results.Json(
                    new { error = "Watchdog persistence is not configured." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            // Stage the change on a copy so a failed save leaves the live config and the watchdog untouched.
            var candidate = WrsmConfigStore.Clone(config);
            candidate.Operations.Watchdog.Enabled = request.Enabled;
            try
            {
                await configStore.SaveAsync(candidate, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Results.Json(
                    new { error = "Watchdog setting could not be saved." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            config.Operations.Watchdog.Enabled = request.Enabled;
            // Enabling is the admin's explicit resume: it also clears a crash-loop suspension.
            store.SetWatchdogEnabled(request.Enabled);
            await audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    session.UserName,
                    "server.watchdog",
                    request.Enabled ? "enabled" : "disabled",
                    true,
                    request.Enabled ? "Auto Restart enabled" : "Auto Restart disabled",
                    0),
                ct);
            return Results.Ok(CreateWatchdogResponse(store.GetState()));
        });
    }

    // A request confirmed for one server that reaches another is refused before anything starts: 409, nothing done.
    private static async Task<IResult> RunOperationAsync(Func<Task<ServerOperationSnapshot>> run)
    {
        try
        {
            return Results.Ok(SanitizeOperationResponse(await run()));
        }
        catch (ActiveServerChangedException)
        {
            return ServerIdentityGuard.ChangedResponse();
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

    private static ServerStateSnapshot CreateSanitizedStateResponse(ServerStateSnapshot state)
    {
        return state with
        {
            WatchdogSuspendedReason = state.WatchdogSuspendedReason is null
                ? null
                : LogResponseSanitizer.SanitizeText(state.WatchdogSuspendedReason),
            ActiveOperation = state.ActiveOperation is null ? null : SanitizeOperationResponse(state.ActiveOperation),
            OperationLog = state.OperationLog.Select(LogResponseSanitizer.SanitizeText).ToArray()
        };
    }

    private static object CreateWatchdogResponse(ServerStateSnapshot state)
    {
        return new
        {
            enabled = state.WatchdogEnabled,
            mode = state.WatchdogMode,
            suspendedReason = state.WatchdogSuspendedReason is null
                ? null
                : LogResponseSanitizer.SanitizeText(state.WatchdogSuspendedReason)
        };
    }

    private static ServerOperationSnapshot SanitizeOperationResponse(ServerOperationSnapshot operation)
    {
        return operation with
        {
            Message = LogResponseSanitizer.SanitizeText(operation.Message)
        };
    }
}

public sealed record RestartRequest(bool UpdateFirst);

public sealed record UpdateRequest(bool StartAfterUpdate);

public sealed record WatchdogRequest(bool Enabled);

