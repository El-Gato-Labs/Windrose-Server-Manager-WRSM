using WRSM.Server.Config;
using WRSM.Server.Security;
using WRSM.Server.Updates;

namespace WRSM.Server.Api;

public static class UpdateEndpoints
{
    public static void MapUpdateEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/updates", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            UpdateCheckService updates) =>
            AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _)
                ? Results.Ok(updates.GetStatus())
                : Results.Unauthorized());

        app.MapPost("/api/v1/updates/check", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            UpdateCheckService updates,
            CancellationToken ct) =>
            AuthGuards.RequireWrite(http, config, sessions, csrf, out _) ?? Results.Ok(await updates.CheckAsync(ct)));
    }
}
