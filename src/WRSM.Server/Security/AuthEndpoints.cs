using WRSM.Server.Config;

namespace WRSM.Server.Security;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/auth/login", async (
            HttpContext http,
            LoginRequest request,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            LoginRateLimiter rateLimiter,
            IServiceProvider services,
            CancellationToken ct) =>
        {
            if (!WRSM.Server.Api.AuthGuards.IsAuthEnabled(config))
            {
                return Results.NotFound();
            }

            CleanupExpiredSessions(sessions, csrf);

            var rateLimitKey = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (rateLimiter.IsLimited(rateLimitKey))
            {
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            }

            if (!PasswordHasher.Verify(request.Password, config.Auth.PasswordHash))
            {
                rateLimiter.RecordFailure(rateLimitKey);
                return Results.Unauthorized();
            }

            rateLimiter.Reset(rateLimitKey);
            if (!string.IsNullOrWhiteSpace(config.Auth.FirstRunPassword))
            {
                config.Auth.FirstRunPassword = null;
                var configStore = services.GetService<WrsmConfigStore>();
                if (configStore is not null)
                {
                    await configStore.SaveAsync(config, ct);
                }
            }

            var session = sessions.CreateSession("admin");
            var csrfToken = csrf.CreateToken(session.Token);

            http.Response.Cookies.Append(
                "wrsm_session",
                session.Token,
                new CookieOptions
                {
                    HttpOnly = true,
                    Path = "/",
                    SameSite = SameSiteMode.Strict,
                    Secure = http.Request.IsHttps
                });

            return Results.Ok(new LoginResponse(csrfToken));
        });

        app.MapPost("/api/v1/auth/logout", (HttpContext http, WrsmConfig config, SessionStore sessions, CsrfService csrf) =>
        {
            if (!WRSM.Server.Api.AuthGuards.IsAuthEnabled(config))
            {
                return Results.NoContent();
            }

            CleanupExpiredSessions(sessions, csrf);

            if (!http.Request.Cookies.TryGetValue("wrsm_session", out var token) ||
                !sessions.TryGetSession(token, out _))
            {
                return Results.Unauthorized();
            }

            if (!http.Request.Headers.TryGetValue("X-WRSM-CSRF", out var csrfToken) ||
                !csrf.Validate(token, csrfToken.ToString()))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            sessions.Remove(token);
            csrf.Remove(token);
            http.Response.Cookies.Delete("wrsm_session", new CookieOptions { Path = "/" });
            return Results.NoContent();
        });

        app.MapGet("/api/v1/session", (HttpContext http, WrsmConfig config, SessionStore sessions, CsrfService csrf) =>
        {
            if (!WRSM.Server.Api.AuthGuards.IsAuthEnabled(config))
            {
                return Results.Ok(new SessionResponse("local", csrf.AuthDisabledCsrfToken, AuthEnabled: false));
            }

            CleanupExpiredSessions(sessions, csrf);

            if (!http.Request.Cookies.TryGetValue("wrsm_session", out var token) ||
                !sessions.TryGetSession(token, out var session))
            {
                return Results.Unauthorized();
            }

            if (!csrf.TryGetToken(token, out var csrfToken))
            {
                return Results.Unauthorized();
            }

            return Results.Ok(new SessionResponse(session.UserName, csrfToken, AuthEnabled: true));
        });
    }

    public static void CleanupExpiredSessions(SessionStore sessions, CsrfService csrf)
    {
        foreach (var token in sessions.RemoveExpired())
        {
            csrf.Remove(token);
        }
    }
}

public sealed record LoginRequest(string Password);
public sealed record LoginResponse(string CsrfToken);
public sealed record SessionResponse(string UserName, string CsrfToken, bool AuthEnabled);
