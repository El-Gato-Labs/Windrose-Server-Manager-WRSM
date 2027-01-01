using WRSM.Server.Config;
using WRSM.Server.Security;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class StatusEndpoints
{
    public static void MapStatusEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/status", async (
            HttpContext http,
            WrsmConfig config,
            SessionStore sessions,
            CsrfService csrf,
            IWindrosePlusDataFiles dataFiles,
            IWindrosePlusClient windrose,
            CancellationToken ct) =>
        {
            if (!AuthGuards.TryRequireSession(http, config, sessions, csrf, out _, out _))
            {
                return Results.Unauthorized();
            }

            // The status file outlives the game: an old snapshot is not the server's state, so it is never served as
            // if it were. WindrosePlus is asked instead, and its own data is held to the same age limit.
            if (dataFiles.ReadStatus() is { } snapshot &&
                WindrosePlusFreshness.IsFresh(snapshot.Timestamp, DateTimeOffset.UtcNow))
            {
                return Results.Ok(snapshot);
            }

            try
            {
                var status = await WindrosePlusTimeout.RunAsync(
                    windrose.GetStatusAsync,
                    ct,
                    WindrosePlusTimeout.ReadTimeout(config));
                if (status.Timestamp.HasValue && !WindrosePlusFreshness.IsFresh(status.Timestamp, DateTimeOffset.UtcNow))
                {
                    return WindrosePlusReadFailure.BadGateway();
                }

                return Results.Ok(status);
            }
            catch (Exception ex) when (WindrosePlusReadFailure.IsDependencyFailure(ex))
            {
                return WindrosePlusReadFailure.BadGateway();
            }
        });
    }
}

