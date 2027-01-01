using WRSM.Server.Alerts;
using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Api;

public static class AlertEndpoints
{
    public static void MapAlertEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/alerts/test", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            AlertService alerts,
            CancellationToken ct) =>
        {
            if (AuthGuards.RequireWrite(http, config, sessions, csrf, out _) is { } refusal)
            {
                return refusal;
            }

            if (string.IsNullOrWhiteSpace(config.Alerts.WebhookUrl))
            {
                return Results.Conflict(new { error = "Save a webhook URL first." });
            }

            var result = await alerts.SendTestAsync(ct);
            return result.Success
                ? Results.Ok(new { message = result.Message })
                : Results.Json(new { error = result.Message }, statusCode: StatusCodes.Status502BadGateway);
        });
    }
}
