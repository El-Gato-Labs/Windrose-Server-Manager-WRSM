using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class ConsoleStreamEndpoints
{
    public static void MapConsoleStreamEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/console/stream", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            string? source,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            if (!ConsoleLogSources.TryParse(source, out var logSource))
            {
                return Results.BadRequest(new { error = "Console source must be game or events." });
            }

            var gameDirectory = config.Operations.GameDirectory;
            if (string.IsNullOrWhiteSpace(gameDirectory))
            {
                return Results.Json(new { error = "No server is selected." }, statusCode: StatusCodes.Status409Conflict);
            }

            var tail = ConsoleLogSources.CreateTail(logSource, gameDirectory);

            http.Response.ContentType = "text/event-stream; charset=utf-8";
            http.Response.Headers.CacheControl = "no-cache, no-transform";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            try
            {
                await ConsoleStreamPump.RunAsync(
                    http.Response.Body,
                    tail,
                    ConsoleStreamTiming.Default,
                    () => GetTerminationReason(http, config, sessions, csrf, gameDirectory),
                    ct);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                // The browser closed the stream (view change, reload, navigation); nothing to report.
            }

            return Results.Empty;
        });
    }

    // The stream follows the server that was selected when it opened. If the selection changes or the session
    // ends, the stream closes so the browser reconnects against the current state instead of tailing a log
    // the user is no longer looking at.
    private static string? GetTerminationReason(
        HttpContext http,
        WrsmConfig config,
        SessionStore sessions,
        CsrfService csrf,
        string gameDirectory)
    {
        if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
        {
            return "Session ended.";
        }

        return string.Equals(config.Operations.GameDirectory, gameDirectory, StringComparison.OrdinalIgnoreCase)
            ? null
            : "The selected server changed.";
    }
}

internal enum ConsoleLogSource
{
    Game,
    Events
}

internal static class ConsoleLogSources
{
    private const string GameLogDescription = "R5.log";
    private const string EventLogDescription = "WindrosePlus event log";

    public static bool TryParse(string? value, out ConsoleLogSource source)
    {
        source = ConsoleLogSource.Game;
        if (string.IsNullOrWhiteSpace(value) || value.Equals("game", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (value.Equals("events", StringComparison.OrdinalIgnoreCase))
        {
            source = ConsoleLogSource.Events;
            return true;
        }

        return false;
    }

    public static LogFileTail CreateTail(ConsoleLogSource source, string gameDirectory)
    {
        return source == ConsoleLogSource.Events
            ? new LogFileTail(() => ResolveNewestEventLog(gameDirectory), EventLogDescription)
            : new LogFileTail(() => ResolveGameLog(gameDirectory), GameLogDescription);
    }

    public static string ResolveGameLog(string gameDirectory)
    {
        return Path.Combine(gameDirectory, "R5", "Saved", "Logs", "R5.log");
    }

    // WindrosePlus writes one JSON-lines file per day (YYYY-MM-DD.log). The newest one is followed, and a
    // later day's file takes over as soon as it appears. Files that do not follow the daily naming are only
    // considered when no daily file exists.
    public static string? ResolveNewestEventLog(string gameDirectory)
    {
        var directory = Path.Combine(gameDirectory, "windrose_plus_data", "logs");
        string[] files;
        try
        {
            files = Directory.GetFiles(directory, "*.log");
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        string? newestDaily = null;
        foreach (var file in files)
        {
            if (!IsDailyLogName(Path.GetFileNameWithoutExtension(file)))
            {
                continue;
            }

            if (newestDaily is null ||
                string.CompareOrdinal(Path.GetFileName(file), Path.GetFileName(newestDaily)) > 0)
            {
                newestDaily = file;
            }
        }

        if (newestDaily is not null)
        {
            return newestDaily;
        }

        return files
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static bool IsDailyLogName(string name)
    {
        return DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }
}

/// <summary>
/// Poll and keepalive intervals of the console stream. Passed explicitly so tests can shorten them.
/// </summary>
internal sealed record ConsoleStreamTiming(TimeSpan PollInterval, TimeSpan KeepAliveInterval)
{
    public static ConsoleStreamTiming Default { get; } = new(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(15));
}

/// <summary>
/// Writes a log tail to a Server-Sent Events stream: <c>line</c> events carry <c>{"t","text"}</c>,
/// <c>status</c> events carry <c>{"text"}</c>, and a comment frame keeps idle connections open.
/// </summary>
internal static class ConsoleStreamPump
{
    public const int ReconnectMilliseconds = 3000;

    public static async Task RunAsync(
        Stream output,
        LogFileTail tail,
        ConsoleStreamTiming timing,
        Func<string?> getTerminationReason,
        CancellationToken cancellationToken)
    {
        await WriteAsync(output, $"retry: {ReconnectMilliseconds}\n\n", cancellationToken);

        var sinceLastWrite = Stopwatch.StartNew();
        var frame = new StringBuilder();
        while (!cancellationToken.IsCancellationRequested)
        {
            var terminationReason = getTerminationReason();
            if (terminationReason is not null)
            {
                await WriteAsync(output, FormatStatus(terminationReason), cancellationToken);
                return;
            }

            var events = await tail.PollAsync(cancellationToken);
            frame.Clear();
            foreach (var tailEvent in events)
            {
                frame.Append(tailEvent.Kind == LogTailEventKind.Line
                    ? FormatLine(tailEvent.Text)
                    : FormatStatus(tailEvent.Text));
            }

            if (frame.Length == 0 && sinceLastWrite.Elapsed >= timing.KeepAliveInterval)
            {
                frame.Append(": keepalive\n\n");
            }

            if (frame.Length > 0)
            {
                await WriteAsync(output, frame.ToString(), cancellationToken);
                sinceLastWrite.Restart();
            }

            if (!tail.HasPending)
            {
                await Task.Delay(timing.PollInterval, cancellationToken);
            }
        }
    }

    private static string FormatLine(string text)
    {
        var payload = JsonSerializer.Serialize(new
        {
            t = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            text = LogResponseSanitizer.SanitizeText(text)
        });
        return $"event: line\ndata: {payload}\n\n";
    }

    private static string FormatStatus(string text)
    {
        var payload = JsonSerializer.Serialize(new { text = LogResponseSanitizer.SanitizeText(text) });
        return $"event: status\ndata: {payload}\n\n";
    }

    private static async Task WriteAsync(Stream output, string frame, CancellationToken cancellationToken)
    {
        await output.WriteAsync(Encoding.UTF8.GetBytes(frame), cancellationToken);
        await output.FlushAsync(cancellationToken);
    }
}
