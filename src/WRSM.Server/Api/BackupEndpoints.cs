using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using WRSM.Server.Audit;
using WRSM.Server.Backups;
using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class BackupEndpoints
{
    private const int MaxAuditTargetLength = 200;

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
            IHostApplicationLifetime lifetime) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            if (!TryParseRunMode(request.Mode, out var mode))
            {
                return Results.BadRequest(new { error = "Backup mode must be Hourly, Daily, or Manual." });
            }

            // Like server operations, a backup belongs to WRSM once it starts: a closed tab or a dropped connection must
            // not cancel it and delete the copy. Only WRSM shutting down does.
            var result = await backups.RunAsync(mode, lifetime.ApplicationStopping);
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

            // The install is not safe to back up (its world is missing after an interrupted restore).
            return result.Conflict
                ? Results.Json(
                    new { success = false, error = result.Message, message = result.Message, complete = false, backupId = (string?)null },
                    statusCode: StatusCodes.Status409Conflict)
                : Results.Ok(result);
        });

        app.MapPost("/api/v1/backups/restore", async (
            HttpContext http,
            BackupRestoreRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            BackupRestoreService restore,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var stopwatch = Stopwatch.StartNew();
            var result = await restore.RestoreAsync(request, session.UserName, ct);
            await audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    session.UserName,
                    "backups.restore",
                    AuditTarget(request.Id),
                    result.Success,
                    result.Message,
                    stopwatch.ElapsedMilliseconds),
                CancellationToken.None);

            return result.Success
                ? Results.Ok(new { success = true, message = result.Message, preRestoreBackupId = result.PreRestoreBackupId })
                : Results.Json(
                    new { success = false, error = result.Message, message = result.Message, preRestoreBackupId = result.PreRestoreBackupId },
                    statusCode: StatusCodeFor(result.Outcome));
        });

        app.MapDelete("/api/v1/backups", async (
            HttpContext http,
            string? id,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ManualBackupService backups,
            AuditLog audit,
            CancellationToken ct) =>
        {
            var guard = RequireWrite(http, config, sessions, csrf, out var session);
            if (guard is not null)
            {
                return guard;
            }

            var stopwatch = Stopwatch.StartNew();
            var result = await backups.DeleteBackupAsync(id, ct);
            var success = result.Outcome == BackupOperationOutcome.Ok;
            await audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    session.UserName,
                    "backups.delete",
                    AuditTarget(id),
                    success,
                    result.Message,
                    stopwatch.ElapsedMilliseconds),
                CancellationToken.None);

            return success
                ? Results.Ok(new { success = true, message = result.Message })
                : Results.Json(
                    new { success = false, error = result.Message, message = result.Message },
                    statusCode: StatusCodeFor(result.Outcome));
        });

        app.MapGet("/api/v1/backups/download", async (
            HttpContext http,
            string? id,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            ManualBackupService backups,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            // The service holds the backup lock until the zip is fully written, so retention and deletes cannot
            // truncate it. It only calls back once the backup exists and the lock is held; every other outcome
            // happens before any byte is written and gets an ordinary error response.
            var result = await backups.DownloadAsync(
                id,
                entry =>
                {
                    http.Response.ContentType = "application/zip";
                    http.Response.Headers[HeaderNames.CacheControl] = "no-store";
                    http.Response.Headers[HeaderNames.ContentDisposition] =
                        new ContentDispositionHeaderValue("attachment") { FileName = DownloadFileName(entry) }.ToString();

                    // ZipArchive writes synchronously and the archive is streamed, never buffered, so it can be many GB.
                    var bodyControl = http.Features.Get<IHttpBodyControlFeature>();
                    if (bodyControl is not null)
                    {
                        bodyControl.AllowSynchronousIO = true;
                    }

                    return http.Response.Body;
                },
                ct);
            return result.Outcome == BackupOperationOutcome.Ok
                ? Results.Empty
                : Results.Json(new { error = result.Message }, statusCode: StatusCodeFor(result.Outcome));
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

    // Only the modes a user may trigger by hand. PreUpdate and PreRestore are taken internally around other operations,
    // and a numeric value must not be accepted as an enum member.
    private static bool TryParseRunMode(string? value, out ManualBackupMode mode)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "hourly":
                mode = ManualBackupMode.Hourly;
                return true;
            case "daily":
                mode = ManualBackupMode.Daily;
                return true;
            case "manual":
                mode = ManualBackupMode.Manual;
                return true;
            default:
                mode = default;
                return false;
        }
    }

    private static int StatusCodeFor(BackupOperationOutcome outcome)
    {
        return outcome switch
        {
            BackupOperationOutcome.Invalid => StatusCodes.Status400BadRequest,
            BackupOperationOutcome.NotFound => StatusCodes.Status404NotFound,
            BackupOperationOutcome.Conflict => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status500InternalServerError
        };
    }

    private static string AuditTarget(string? id)
    {
        var target = id ?? "";
        return target.Length > MaxAuditTargetLength ? target[..MaxAuditTargetLength] : target;
    }

    private static string DownloadFileName(ManualBackupEntry entry)
    {
        var serverName = string.IsNullOrWhiteSpace(entry.ServerName) ? "server" : entry.ServerName;
        return $"{SanitizeFileNamePart(serverName)}-{SanitizeFileNamePart(entry.Mode.ToLowerInvariant())}-{SanitizeFileNamePart(entry.Name)}.zip";
    }

    private static string SanitizeFileNamePart(string value)
    {
        var characters = value
            .Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_')
            .ToArray();
        var sanitized = new string(characters).Trim('.', '_');
        return sanitized.Length == 0 ? "backup" : sanitized;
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
            recoveryNotice = state.RecoveryNotice,
            recoveryBlocked = state.RecoveryBlocked,
            backups = state.Backups.Select(backup => new
            {
                id = backup.Id,
                name = backup.Name,
                fullPath = backup.FullPath,
                mode = backup.Mode,
                createdAt = backup.CreatedAt,
                note = backup.Note,
                sourceProfile = backup.SourceProfile,
                sizeBytes = backup.SizeBytes,
                complete = backup.Complete,
                legacy = backup.Legacy,
                serverName = backup.ServerName,
                serverId = backup.ServerId,
                hasWorld = backup.HasWorld,
                takenWhileRunning = backup.TakenWhileRunning
            })
        };
    }
}

public sealed record BackupRunRequest(string? Mode);
