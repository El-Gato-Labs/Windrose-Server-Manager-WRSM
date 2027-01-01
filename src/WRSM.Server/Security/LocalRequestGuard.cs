using System.Globalization;
using Microsoft.Net.Http.Headers;
using WRSM.Server.Config;

namespace WRSM.Server.Security;

public static class LocalRequestGuardExtensions
{
    public static IApplicationBuilder UseLocalRequestGuard(this IApplicationBuilder app)
    {
        return app.UseMiddleware<LocalRequestGuard>();
    }
}

/// <summary>
/// Pins WRSM to the Windows account that runs it, to requests that are addressed to the loopback host names,
/// and rejects cross-site browser requests. The loopback bind alone does not stop other local accounts, DNS
/// rebinding or cross-site pages, so the peer account, Host and Origin / Sec-Fetch-Site are validated on every
/// request, independent of whether authentication is enabled.
/// </summary>
public sealed class LocalRequestGuard
{
    public const string HostRejectedMessage = "WRSM only accepts requests addressed to localhost.";
    public const string CrossOriginRejectedMessage = "Cross-origin requests are not allowed.";

    private const string SecFetchSiteHeader = "Sec-Fetch-Site";
    private static readonly PathString ApiPath = new("/api");

    private readonly RequestDelegate _next;
    private readonly WrsmConfig _config;
    private readonly LocalAccountGate _accountGate;

    public LocalRequestGuard(RequestDelegate next, WrsmConfig config, LocalAccountGate accountGate)
    {
        _next = next;
        _config = config;
        _accountGate = accountGate;
    }

    public Task InvokeAsync(HttpContext context)
    {
        ApplySecurityHeaders(context.Response);

        // Checked first so another account learns nothing about the host or origin rules, and closed after the
        // response so the rejected connection is not reused.
        if (!_accountGate.IsAllowed(context))
        {
            context.Response.Headers.Connection = "close";
            return RejectAsync(context, StatusCodes.Status403Forbidden, LocalAccountGate.RejectedMessage);
        }

        var request = context.Request;
        var configuredPort = _config.Server.Port;

        if (!TryParseAuthority(request.Host.Value, out var hostAuthority) ||
            !IsAllowedAuthority(hostAuthority, configuredPort))
        {
            return RejectAsync(context, StatusCodes.Status400BadRequest, HostRejectedMessage);
        }

        // Safe methods are not covered by the Origin check below, but a cross-site page can still open the
        // console event stream or start a backup download (which holds the backup lock) with a plain GET.
        // Browsers label every such request with Sec-Fetch-Site, so any API request that is not same-origin
        // or user-initiated is refused. The static UI stays reachable by cross-site top-level navigation.
        if (request.Path.StartsWithSegments(ApiPath, StringComparison.OrdinalIgnoreCase) &&
            !IsSameOriginFetchSite(request))
        {
            return RejectAsync(context, StatusCodes.Status403Forbidden, CrossOriginRejectedMessage);
        }

        if (IsStateChangingMethod(request.Method) &&
            !IsSameOriginBrowserRequest(request, hostAuthority, configuredPort))
        {
            return RejectAsync(context, StatusCodes.Status403Forbidden, CrossOriginRejectedMessage);
        }

        return _next(context);
    }

    private static void ApplySecurityHeaders(HttpResponse response)
    {
        var headers = response.Headers;
        headers[HeaderNames.XContentTypeOptions] = "nosniff";
        headers[HeaderNames.XFrameOptions] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers[HeaderNames.ContentSecurityPolicy] = "frame-ancestors 'none'";
    }

    private static Task RejectAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new { error = message });
    }

    private static bool IsStateChangingMethod(string method)
    {
        return !(HttpMethods.IsGet(method) ||
                 HttpMethods.IsHead(method) ||
                 HttpMethods.IsOptions(method) ||
                 HttpMethods.IsTrace(method));
    }

    // Requests without Origin/Sec-Fetch-Site come from non-browser tools (curl, scripts) and are left to the
    // regular session and CSRF checks. A browser always attaches at least Origin to a cross-site write.
    private static bool IsSameOriginBrowserRequest(HttpRequest request, Authority hostAuthority, int configuredPort)
    {
        if (request.Headers.TryGetValue(HeaderNames.Origin, out var origin) &&
            (origin.Count != 1 || !IsAllowedOrigin(origin[0], request.Scheme, hostAuthority, configuredPort)))
        {
            return false;
        }

        return IsSameOriginFetchSite(request);
    }

    // A missing Sec-Fetch-Site means the client is not a browser that sends fetch metadata. A browser that does
    // send it labels cross-origin requests "same-site" or "cross-site"; "none" is a user-initiated navigation.
    private static bool IsSameOriginFetchSite(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(SecFetchSiteHeader, out var fetchSite))
        {
            return true;
        }

        return fetchSite.Count == 1 &&
               (string.Equals(fetchSite[0], "same-origin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fetchSite[0], "none", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsAllowedOrigin(string? origin, string requestScheme, Authority hostAuthority, int configuredPort)
    {
        if (string.IsNullOrEmpty(origin))
        {
            return false;
        }

        var schemeSeparator = origin.IndexOf("://", StringComparison.Ordinal);
        if (schemeSeparator <= 0 ||
            !origin.AsSpan(0, schemeSeparator).Equals(requestScheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!TryParseAuthority(origin[(schemeSeparator + 3)..], out var originAuthority) ||
            !IsAllowedAuthority(originAuthority, configuredPort))
        {
            return false;
        }

        // A browser on the configured port always sends it explicitly, so a port-less Origin is only
        // same-origin when the request itself arrived without a port (in-process test servers, proxies).
        return originAuthority.Port is not null || hostAuthority.Port is null;
    }

    private static bool IsAllowedAuthority(Authority authority, int configuredPort)
    {
        return IsLoopbackHostName(authority.Host) &&
               (authority.Port is null || authority.Port == configuredPort);
    }

    private static bool IsLoopbackHostName(string host)
    {
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("127.0.0.1", StringComparison.Ordinal) ||
               host.Equals("[::1]", StringComparison.Ordinal);
    }

    // Strict host[:port] parser. Anything that is not exactly a host name with an optional numeric port
    // (userinfo, paths, empty ports, unbracketed IPv6) is rejected instead of being interpreted leniently.
    private static bool TryParseAuthority(string? value, out Authority authority)
    {
        authority = default;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        string host;
        string portText;
        if (value[0] == '[')
        {
            var close = value.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            host = value[..(close + 1)];
            var rest = value[(close + 1)..];
            if (rest.Length == 0)
            {
                authority = new Authority(host, null);
                return true;
            }

            if (rest[0] != ':')
            {
                return false;
            }

            portText = rest[1..];
        }
        else
        {
            var colon = value.IndexOf(':');
            if (colon < 0)
            {
                authority = new Authority(value, null);
                return true;
            }

            if (colon != value.LastIndexOf(':'))
            {
                return false;
            }

            host = value[..colon];
            portText = value[(colon + 1)..];
        }

        if (portText.Length is 0 or > 5 ||
            !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535)
        {
            return false;
        }

        authority = new Authority(host, port);
        return true;
    }

    private readonly record struct Authority(string Host, int? Port);
}
