using WRSM.Server.Audit;
using WRSM.Server.Operations;
using WRSM.Server.Config;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class LogEndpoints
{
    public static void MapLogEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/logs/audit", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            AuditLog audit,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            var entries = await audit.ReadRecentAsync(100, ct);
            return Results.Ok(entries.Select(LogResponseSanitizer.SanitizeAuditEntry));
        });

        app.MapGet("/api/v1/logs/rcon", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusDataFiles dataFiles,
            IWindrosePlusClient windrose,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            if (dataFiles.ReadRconLog() is { } fileEntries)
            {
                return Results.Ok(fileEntries.Select(LogResponseSanitizer.SanitizeRconLogEntry));
            }

            try
            {
                var entries = await WindrosePlusTimeout.RunAsync(
                    windrose.GetRconLogAsync,
                    ct,
                    WindrosePlusTimeout.ReadTimeout(config));
                return Results.Ok(entries.Select(LogResponseSanitizer.SanitizeRconLogEntry));
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
                return WindrosePlusReadFailure.BadGateway();
            }
        });

        app.MapGet("/api/v1/logs/operation", (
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
    }
}

internal static class LogResponseSanitizer
{
    public static AuditLogEntryResponse SanitizeAuditEntry(AuditEntry entry)
    {
        return new AuditLogEntryResponse(
            entry.Timestamp,
            entry.Admin,
            entry.Action,
            SanitizeText(entry.Target),
            entry.Success,
            SanitizeText(entry.Message),
            entry.DurationMs);
    }

    public static RconLogEntryResponse SanitizeRconLogEntry(WindroseRconLogEntry entry)
    {
        return new RconLogEntryResponse(
            SanitizeText(entry.Command),
            SanitizeText(entry.Status),
            SanitizeText(entry.Message),
            entry.Timestamp);
    }

    public static string SanitizeText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var sanitized = new System.Text.StringBuilder(value.Length);
        var index = 0;
        while (index < value.Length)
        {
            if (IsPathStart(value, index))
            {
                sanitized.Append("[path]", 0, "[path]".Length);
                index = FindPathEnd(value, index);
                continue;
            }

            sanitized.Append(value[index]);
            index++;
        }

        return sanitized.ToString();
    }

    private static bool IsPathStart(string value, int index)
    {
        return IsDrivePathStart(value, index) || IsUncPathStart(value, index);
    }

    private static bool IsDrivePathStart(string value, int index)
    {
        return index + 2 < value.Length
            && char.IsAsciiLetter(value[index])
            && value[index + 1] == ':'
            && value[index + 2] == '\\';
    }

    private static bool IsUncPathStart(string value, int index)
    {
        return index + 2 < value.Length
            && value[index] == '\\'
            && value[index + 1] == '\\'
            && value[index + 2] != '\\';
    }

    private static int FindPathEnd(string value, int start)
    {
        var end = start;
        while (end < value.Length && !IsPathTerminator(value[end]) && !IsPathBoundaryPhrase(value, end))
        {
            end++;
        }

        return end;
    }

    private static bool IsPathTerminator(char value)
    {
        return value is '"' or '\'' or ',' or ';' or '\r' or '\n' or '|';
    }

    private static bool IsPathBoundaryPhrase(string value, int index)
    {
        if (value[index] != ' ')
        {
            return false;
        }

        return value.AsSpan(index).StartsWith(" from ", StringComparison.OrdinalIgnoreCase) ||
            value.AsSpan(index).StartsWith(" using ", StringComparison.OrdinalIgnoreCase);
    }

}

internal sealed record AuditLogEntryResponse(
    DateTimeOffset Timestamp,
    string Admin,
    string Action,
    string Target,
    bool Success,
    string Message,
    long DurationMs);

internal sealed record RconLogEntryResponse(
    string Command,
    string Status,
    string Message,
    DateTimeOffset? Timestamp);

