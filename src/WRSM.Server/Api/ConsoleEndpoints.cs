using System.Diagnostics;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class ConsoleEndpoints
{
    public static void MapConsoleEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/console/commands", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusCommandCatalog catalog,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            // An empty list is only ever WindrosePlus saying it has no commands; a list that could not be read is an
            // error, so the console never shows "no commands" for a dashboard that was merely too busy to answer.
            var read = await catalog.ReadCommandsAsync(ct);
            if (read.FailureReason is not null && read.Commands.Count == 0)
            {
                return Results.Json(
                    new { error = WindrosePlusCommandCatalog.CommandListUnavailablePrefix + read.FailureReason },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Ok(read.Commands);
        });

        app.MapPost("/api/v1/console/rcon", async (
            HttpContext http,
            RconRequest request,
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

            if (string.IsNullOrWhiteSpace(request.Command))
            {
                return Results.BadRequest(new { error = "Command is required." });
            }

            if (!IsWindrosePlusCommand(request.Command))
            {
                return Results.BadRequest(new { error = "Console commands must start with wp. and be supported by WindrosePlus." });
            }

            var watch = Stopwatch.StartNew();
            RconResult result;
            try
            {
                result = await WindrosePlusTimeout.RunAsync(
                    innerCt => windrose.SendRconAsync(request.Command, innerCt),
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
                    "console.rcon",
                    request.Command,
                    result.Success,
                    result.Message,
                    watch.ElapsedMilliseconds),
                ct);

            return Results.Ok(result);
        });
    }

    private static string CreateFailureMessage(Exception exception)
    {
        return string.IsNullOrWhiteSpace(exception.Message)
            ? $"RCON request failed: {exception.GetType().Name}"
            : $"RCON request failed: {exception.Message}";
    }

    private static bool IsWindrosePlusCommand(string? command)
    {
        return WindrosePlusCommandCatalog.IsWindrosePlusCommand(command);
    }
}

public sealed record RconRequest(string Command);

