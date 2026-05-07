using WRSM.Server.Audit;
using WRSM.Server.Backups;
using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class BackupEndpoints
{
    public static void MapBackupEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/backups", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ManualBackupService backups) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(SanitizeState(backups.GetState()));
        });

        app.MapPost("/api/v1/backups/run", async (
            HttpContext http,
            BackupRunRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ManualBackupService backups,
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

            if (!Enum.TryParse<ManualBackupMode>(request.Mode, ignoreCase: true, out var mode))
            {
                return Results.BadRequest(new { error = "Backup mode must be Hourly or Daily." });
            }

            var result = await backups.RunAsync(mode, ct);
            await audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    session.UserName,
                    "backups.run",
                    mode.ToString(),
                    result.Success,
                    result.Message,
                    0),
                CancellationToken.None);

            return Results.Ok(result);
        });
    }

    private static object SanitizeState(ManualBackupState state)
    {
        return new
        {
            directory = state.Directory,
            runnerAvailable = state.RunnerAvailable,
            runner = state.Runner,
            timeZoneId = state.TimeZoneId,
            hourlyTaskName = state.HourlyTaskName,
            dailyTaskName = state.DailyTaskName,
            backups = state.Backups.Select(backup => new
            {
                name = backup.Name,
                fullPath = backup.FullPath,
                mode = backup.Mode,
                createdAt = backup.CreatedAt,
                note = backup.Note,
                sourceProfile = backup.SourceProfile
            })
        };
    }
}

public sealed record BackupRunRequest(string Mode);
