using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/health", async (
            IWindrosePlusClient windrose,
            IWindrosePlusDataFiles dataFiles,
            CancellationToken ct) =>
        {
            if (dataFiles.ReadHealth() is { } fileHealth)
            {
                return Results.Ok(new
                {
                    status = string.Equals(fileHealth.Status, "running", StringComparison.OrdinalIgnoreCase) ? "ok" : "degraded",
                    app = "WRSM",
                    version = "0.1.0",
                    windrosePlus = fileHealth
                });
            }

            try
            {
                var health = await windrose.GetHealthAsync(ct);
                return Results.Ok(new
                {
                    status = "ok",
                    app = "WRSM",
                    version = "0.1.0",
                    windrosePlus = health
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return Results.Ok(new
                {
                    status = "degraded",
                    app = "WRSM",
                    version = "0.1.0",
                    windrosePlus = new { status = "unreachable" }
                });
            }
        });
    }
}
