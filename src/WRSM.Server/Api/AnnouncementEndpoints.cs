using System.Diagnostics;
using WRSM.Server.Audit;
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
            IWindrosePlusClient windrose,
            AuditLog audit,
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

            var message = NormalizeMessage(request.Message);
            if (string.IsNullOrWhiteSpace(message))
            {
                return Results.BadRequest(new { error = "Announcement message is required." });
            }

            if (message.Length > 500)
            {
                return Results.BadRequest(new { error = "Announcement message must be 500 characters or fewer." });
            }

            var watch = Stopwatch.StartNew();
            RconResult result;
            try
            {
                result = await WindrosePlusTimeout.RunAsync(
                    innerCt => windrose.SendRconAsync("wp.say", [message], innerCt),
                    ct,
                    WindrosePlusTimeout.CommandTimeout(config));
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
                    session.UserName,
                    "announcements.send",
                    "server",
                    result.Success,
                    result.Message,
                    watch.ElapsedMilliseconds),
                ct);

            return Results.Ok(result);
        });
    }

    private static string NormalizeMessage(string? message)
    {
        return (message ?? "")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
    }

    private static string CreateFailureMessage(Exception exception)
    {
        return string.IsNullOrWhiteSpace(exception.Message)
            ? $"RCON request failed: {exception.GetType().Name}"
            : $"RCON request failed: {exception.Message}";
    }
}

public sealed record AnnouncementRequest(string? Message);
