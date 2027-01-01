using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class AuthGuards
{
    // Internal identifier of the synthetic session used while authentication is disabled. It is not a
    // credential: CsrfService issues a separate random per-process token for that mode and never accepts
    // this value as a CSRF token.
    public const string AuthDisabledToken = "wrsm-auth-disabled";

    public static bool IsAuthEnabled(WrsmConfig config)
    {
        return config.Auth.Enabled;
    }

    public static bool TryRequireSession(
        HttpContext http,
        WrsmConfig config,
        SessionStore sessions,
        CsrfService csrf,
        out string token,
        out Session session)
    {
        if (!IsAuthEnabled(config))
        {
            token = AuthDisabledToken;
            session = new Session(AuthDisabledToken, "local", DateTimeOffset.MaxValue);
            return true;
        }

        AuthEndpoints.CleanupExpiredSessions(sessions, csrf);

        if (http.Request.Cookies.TryGetValue("wrsm_session", out var foundToken) &&
            !string.IsNullOrWhiteSpace(foundToken) &&
            sessions.TryGetSession(foundToken, out session))
        {
            token = foundToken;
            return true;
        }

        token = "";
        session = default!;
        return false;
    }

    // For state-changing endpoints: a session and its CSRF token. Returns the response to send when either is missing.
    public static IResult? RequireWrite(
        HttpContext http,
        WrsmConfig config,
        SessionStore sessions,
        CsrfService csrf,
        out Session session)
    {
        if (!TryRequireSession(http, config, sessions, csrf, out var token, out session))
        {
            return Results.Unauthorized();
        }

        return http.Request.Headers.TryGetValue("X-WRSM-CSRF", out var csrfToken) && csrf.Validate(token, csrfToken.ToString())
            ? null
            : Results.StatusCode(StatusCodes.Status403Forbidden);
    }
}

