using System.Net;
using System.Net.Http.Json;
using WRSM.Server.Config;

namespace WRSM.Server.Alerts;

public sealed record AlertSendResult(bool Success, string Message);

public interface IAlertSender
{
    Task<AlertSendResult> SendAsync(Alert alert, CancellationToken cancellationToken);
}

// Posts one alert to the configured webhook. Failure messages never contain the URL: whoever has it can post to the channel.
public sealed class WebhookAlertSender : IAlertSender
{
    public const int MaxContentLength = 1900;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly WrsmConfig _config;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public WebhookAlertSender(HttpClient http, WrsmConfig config)
        : this(http, config, Task.Delay)
    {
    }

    internal WebhookAlertSender(HttpClient http, WrsmConfig config, Func<TimeSpan, CancellationToken, Task> delay)
    {
        _http = http;
        _config = config;
        _delay = delay;
    }

    public static bool TryValidateUrl(string? value, out string normalized, out string error)
    {
        normalized = (value ?? "").Trim();
        error = "";
        if (normalized.Length == 0)
        {
            return true;
        }

        if (normalized.Length > 2048 ||
            !Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "alerts.webhookUrl must be an https:// address.";
            return false;
        }

        return true;
    }

    public async Task<AlertSendResult> SendAsync(Alert alert, CancellationToken cancellationToken)
    {
        if (!TryValidateUrl(_config.Alerts.WebhookUrl, out var url, out _) || url.Length == 0)
        {
            return new AlertSendResult(false, "No valid webhook URL is configured.");
        }

        var target = new Uri(url);
        var payload = BuildPayload(target, alert, ActiveServerName(_config));
        for (var attempt = 1; ; attempt++)
        {
            string failure;
            var retryAfter = TimeSpan.FromSeconds(Math.Pow(3, attempt - 1));
            try
            {
                using var response = await _http.PostAsJsonAsync(target, payload, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return new AlertSendResult(true, "Alert sent.");
                }

                failure = $"The webhook answered {(int)response.StatusCode}.";
                if (response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500)
                {
                    return new AlertSendResult(false, failure);
                }

                if (response.Headers.RetryAfter?.Delta is { } requested)
                {
                    retryAfter = requested;
                }
            }
            catch (HttpRequestException)
            {
                failure = "The webhook could not be reached.";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                failure = "The webhook did not answer in time.";
            }

            if (attempt >= MaxAttempts)
            {
                return new AlertSendResult(false, failure);
            }

            await _delay(retryAfter < MaxRetryDelay ? retryAfter : MaxRetryDelay, cancellationToken);
        }
    }

    internal static object BuildPayload(Uri target, Alert alert, string serverName)
    {
        var host = target.Host;
        if (IsHost(host, "discord.com") || IsHost(host, "discordapp.com"))
        {
            // Player and server names are shown as typed, so nothing in them may ping anyone.
            return new
            {
                username = "WRSM",
                content = Limit($"**{alert.Title}** ({serverName})\n{alert.Message}"),
                allowed_mentions = new { parse = Array.Empty<string>() }
            };
        }

        if (IsHost(host, "slack.com"))
        {
            return new { text = Limit(EscapeSlack($"*{alert.Title}* ({serverName})\n{alert.Message}")) };
        }

        return new
        {
            source = "WRSM",
            @event = alert.Kind.ToString(),
            server = serverName,
            title = alert.Title,
            message = alert.Message,
            timestamp = alert.Timestamp
        };
    }

    private static string ActiveServerName(WrsmConfig config)
    {
        var active = config.Servers.FirstOrDefault(server => string.Equals(server.Id, config.ActiveServerId, StringComparison.Ordinal));
        return string.IsNullOrWhiteSpace(active?.Name) ? "Windrose server" : active.Name;
    }

    private static bool IsHost(string host, string domain)
    {
        return host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    private static string EscapeSlack(string text)
    {
        return text
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }

    private static string Limit(string text)
    {
        return text.Length <= MaxContentLength ? text : text[..MaxContentLength] + "...";
    }
}
