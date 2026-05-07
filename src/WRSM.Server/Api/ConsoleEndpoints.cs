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
            IWindrosePlusClient windrose,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            try
            {
                var commands = await WindrosePlusTimeout.RunAsync(
                    windrose.GetCommandsAsync,
                    ct,
                    WindrosePlusTimeout.OptionalReadTimeout(config));
                var filtered = FilterWindrosePlusCommands(commands);
                if (filtered.Count > 0)
                {
                    return Results.Ok(filtered);
                }
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
            }

            return Results.Ok(await ReadCommandsFromHelpAsync(windrose, config, ct));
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

    private static IReadOnlyList<WindroseCommand> FilterWindrosePlusCommands(IReadOnlyList<WindroseCommand> commands)
    {
        return commands
            .Where(command => IsWindrosePlusCommand(command.Name))
            .OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static async Task<IReadOnlyList<WindroseCommand>> ReadCommandsFromHelpAsync(
        IWindrosePlusClient windrose,
        WrsmConfig config,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await WindrosePlusTimeout.RunAsync(
                innerCt => windrose.SendRconAsync("wp.help", innerCt),
                cancellationToken,
                WindrosePlusTimeout.OptionalReadTimeout(config));
            return result.Success
                ? ParseWindrosePlusHelp(result.Message)
                : Array.Empty<WindroseCommand>();
        }
        catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
        {
            return Array.Empty<WindroseCommand>();
        }
    }

    private static IReadOnlyList<WindroseCommand> ParseWindrosePlusHelp(string? helpText)
    {
        if (string.IsNullOrWhiteSpace(helpText))
        {
            return Array.Empty<WindroseCommand>();
        }

        var commands = new List<WindroseCommand>();
        var category = "";
        foreach (var rawLine in helpText.Split('\n', StringSplitOptions.TrimEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("[", StringComparison.Ordinal) &&
                line.EndsWith("]", StringComparison.Ordinal) &&
                line.Length > 2)
            {
                category = line[1..^1];
                continue;
            }

            if (!line.StartsWith("wp.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var parts = line.Split(" - ", 2, StringSplitOptions.TrimEntries);
            var usage = parts[0];
            var name = usage.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (!IsWindrosePlusCommand(name))
            {
                continue;
            }

            commands.Add(new WindroseCommand(
                name!,
                usage,
                parts.Length == 2 ? parts[1] : "",
                category));
        }

        return commands
            .GroupBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static bool IsWindrosePlusCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        var trimmed = command.TrimStart();
        return trimmed.StartsWith("wp.", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record RconRequest(string Command);

