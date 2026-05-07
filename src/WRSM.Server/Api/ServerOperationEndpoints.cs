using WRSM.Server.Operations;
using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class ServerOperationEndpoints
{
    public static void MapServerOperationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/server/state", (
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

            return Results.Ok(CreateSanitizedStateResponse(store.GetState()));
        });

        app.MapPost("/api/v1/server/start", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationsService service,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            return Results.Ok(SanitizeOperationResponse(await service.StartAsync(session.UserName, ct)));
        });

        app.MapPost("/api/v1/server/stop", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationsService service,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            return Results.Ok(SanitizeOperationResponse(await service.StopAsync(session.UserName, ct)));
        });

        app.MapPost("/api/v1/server/restart", async (
            HttpContext http,
            RestartRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationsService service,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            return Results.Ok(SanitizeOperationResponse(await service.RestartAsync(session.UserName, request.UpdateFirst, ct)));
        });

        app.MapPost("/api/v1/server/update", async (
            HttpContext http,
            UpdateRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationsService service,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            return Results.Ok(SanitizeOperationResponse(await service.UpdateWhileStoppedAsync(session.UserName, request.StartAfterUpdate, ct)));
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

            var state = store.GetState();
            return Results.Ok(new { enabled = state.WatchdogEnabled, mode = state.WatchdogMode });
        });

        app.MapPut("/api/v1/server/watchdog", (
            HttpContext http,
            WatchdogRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerOperationStore store) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out _);
            if (guard is not null)
            {
                return guard;
            }

            store.SetWatchdogEnabled(request.Enabled);
            var state = store.GetState();
            return Results.Ok(new { enabled = state.WatchdogEnabled, mode = state.WatchdogMode });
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

    private static ServerStateSnapshot CreateSanitizedStateResponse(ServerStateSnapshot state)
    {
        return state with
        {
            ActiveOperation = state.ActiveOperation is null ? null : SanitizeOperationResponse(state.ActiveOperation),
            OperationLog = state.OperationLog.Select(LogResponseSanitizer.SanitizeText).ToArray()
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

