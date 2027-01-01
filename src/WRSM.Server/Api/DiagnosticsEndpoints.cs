using System.Globalization;
using System.Text.Json;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Diagnostics;
using WRSM.Server.Operations;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class DiagnosticsEndpoints
{
    public static void MapDiagnosticsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/diagnostics/bundle", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            DiagnosticsBundle bundle,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            return Results.File(await bundle.CreateAsync(ct), "application/zip", $"wrsm-diagnostics-{stamp}.zip");
        });

        app.MapGet("/api/v1/startup", (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IStartupRegistration startup) =>
            AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _)
                ? Results.Ok(new StartupResponse(startup.Supported, startup.IsEnabled()))
                : Results.Unauthorized());

        app.MapPut("/api/v1/startup", async (
            JsonElement request,
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IStartupRegistration startup,
            AuditLog audit,
            CancellationToken ct) =>
        {
            if (AuthGuards.RequireWrite(http, config, sessions, csrf, out var session) is { } refusal)
            {
                return refusal;
            }

            if (request.ValueKind != JsonValueKind.Object ||
                !request.TryGetProperty("enabled", out var enabled) ||
                enabled.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
            {
                return Results.BadRequest(new { error = "enabled must be a boolean." });
            }

            try
            {
                startup.SetEnabled(enabled.GetBoolean());
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return Results.Json(
                    new { error = "Windows did not allow the sign-in entry to be changed." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            await audit.AppendAsync(
                new AuditEntry(
                    DateTimeOffset.UtcNow,
                    session.UserName,
                    "startup.update",
                    "sign-in",
                    true,
                    enabled.GetBoolean() ? "enabled" : "disabled",
                    0),
                ct);
            return Results.Ok(new StartupResponse(startup.Supported, startup.IsEnabled()));
        });
    }

    private sealed record StartupResponse(bool Supported, bool Enabled);
}
