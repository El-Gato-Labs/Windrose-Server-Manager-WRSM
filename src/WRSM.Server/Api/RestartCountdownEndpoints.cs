using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class RestartCountdownEndpoints
{
    public const int MaxReasonLength = 200;
    public const string NotRunningMessage = "The server is not running.";
    public const string AlreadyPendingMessage = "A restart countdown is already pending.";

    public static void MapRestartCountdownEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/server/restart/countdown", async (
            HttpContext http,
            RestartCountdownRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            RestartCountdownService countdown,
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

            if (request.Minutes is < RestartCountdownService.MinMinutes or > RestartCountdownService.MaxMinutes)
            {
                return Results.BadRequest(new
                {
                    error = $"minutes must be between {RestartCountdownService.MinMinutes} and {RestartCountdownService.MaxMinutes}."
                });
            }

            if (!TryNormalizeReason(request.Reason, out var reason, out var reasonError))
            {
                return Results.BadRequest(new { error = reasonError });
            }

            var result = await countdown.StartAsync(
                request.Minutes,
                request.UpdateFirst,
                session.UserName,
                reason,
                RestartCountdownService.SourceManual,
                // Like server operations, a countdown must not be abandoned half-started when the browser drops
                // the request; only application shutdown cancels it.
                lifetime.ApplicationStopping,
                expectedServerId);
            return result.Outcome switch
            {
                RestartCountdownStartOutcome.Started when result.Pending is { } pending =>
                    Results.Json(CreatePendingResponse(pending), statusCode: StatusCodes.Status202Accepted),
                RestartCountdownStartOutcome.ActiveServerChanged =>
                    ServerIdentityGuard.ChangedResponse(),
                RestartCountdownStartOutcome.AlreadyPending =>
                    Results.Conflict(new { error = AlreadyPendingMessage }),
                RestartCountdownStartOutcome.OperationActive =>
                    Results.Conflict(new { error = ConfigWriteGuard.OperationInProgressMessage }),
                RestartCountdownStartOutcome.NotRunning =>
                    Results.Conflict(new { error = NotRunningMessage }),
                RestartCountdownStartOutcome.MessagingUnavailable =>
                    Results.Conflict(new { error = result.Error ?? WindrosePlusCommandCatalog.NoBroadcastMessage }),
                _ => Results.Json(
                    new { error = "Could not determine whether the server is running; no restart was scheduled." },
                    statusCode: StatusCodes.Status503ServiceUnavailable)
            };
        });

        app.MapGet("/api/v1/server/restart/pending", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            RestartCountdownService countdown) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            // No countdown is a JSON null body, not an empty one, so clients can always parse the response.
            return countdown.Pending is { } pending
                ? Results.Ok(CreatePendingResponse(pending))
                : Results.Text("null", "application/json");
        });

        app.MapDelete("/api/v1/server/restart/pending", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            RestartCountdownService countdown,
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

            if (expectedServerId is not null && !ActiveServerIdentity.Matches(config, expectedServerId))
            {
                return ServerIdentityGuard.ChangedResponse();
            }

            return Results.Ok(new { cancelled = await countdown.CancelAsync(session.UserName, lifetime.ApplicationStopping) });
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

    // The reason is read aloud to players, so it must be a single printable line.
    private static bool TryNormalizeReason(string? value, out string? reason, out string error)
    {
        reason = null;
        error = "";
        var text = (value ?? "")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (text.Length == 0)
        {
            return true;
        }

        if (text.Length > MaxReasonLength)
        {
            error = $"reason must be {MaxReasonLength} characters or fewer.";
            return false;
        }

        if (text.Any(char.IsControl))
        {
            error = "reason cannot contain control characters.";
            return false;
        }

        reason = text;
        return true;
    }

    private static object CreatePendingResponse(PendingRestart pending)
    {
        return new
        {
            id = pending.Id,
            executeAt = pending.ExecuteAt,
            updateFirst = pending.UpdateFirst,
            reason = pending.Reason,
            actor = pending.Actor,
            source = pending.Source,
            warningsSent = pending.WarningsSent,
            lastWarningError = pending.LastWarningError is null
                ? null
                : LogResponseSanitizer.SanitizeText(pending.LastWarningError)
        };
    }
}

public sealed record RestartCountdownRequest(int Minutes, bool UpdateFirst, string? Reason);
