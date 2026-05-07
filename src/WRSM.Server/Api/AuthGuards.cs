using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class AuthGuards
{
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
}

