using WRSM.Server.Config;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class AnnouncementEndpoints
{
    public static void MapAnnouncementEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/announcements", async (
            HttpContext http,
            AnnouncementRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ServerAnnouncer announcer,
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

            if (!ServerAnnouncer.TryNormalize(request.Message, out var message, out var error))
            {
                return Results.BadRequest(new { error });
            }

            var availability = await announcer.GetAvailabilityAsync(ct);
            if (!availability.Available)
            {
                return Results.Conflict(new { error = availability.Reason });
            }

            return Results.Ok(await announcer.SayAsync(message, session.UserName, ct));
        });
    }
}

public sealed record AnnouncementRequest(string? Message);
