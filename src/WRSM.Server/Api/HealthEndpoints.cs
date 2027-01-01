using System.Reflection;
using WRSM.Server.Operations;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Api;

public static class HealthEndpoints
{
    public static void MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/health", async (
            IWindrosePlusClient windrose,
            IWindrosePlusDataFiles dataFiles,
            IServerProcessManager processes,
            CancellationToken ct) =>
        {
            if (dataFiles.ReadHealth() is { } readHealth)
            {
                // The heartbeat files outlive the game: a fresh-looking file is not health when the game process is gone.
                var fileHealth = await ConfirmGameRunningAsync(readHealth, processes, ct);
                return Results.Ok(new
                {
                    status = string.Equals(fileHealth.Status, "running", StringComparison.OrdinalIgnoreCase) ? "ok" : "degraded",
                    app = "WRSM",
                    version = WrsmVersion.Current,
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
                    version = WrsmVersion.Current,
                    windrosePlus = health
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return Results.Ok(new
                {
                    status = "degraded",
                    app = "WRSM",
                    version = WrsmVersion.Current,
                    windrosePlus = new { status = "unreachable" }
                });
            }
        });
    }

    private static async Task<WindrosePlusHealth> ConfirmGameRunningAsync(
        WindrosePlusHealth health,
        IServerProcessManager processes,
        CancellationToken cancellationToken)
    {
        if (health.IsStale)
        {
            return health;
        }

        try
        {
            var game = await processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
            if (game.State is ManagedProcessState.Stopped or ManagedProcessState.Failed)
            {
                return health with { Status = WindrosePlusHealth.StaleStatus, Reason = "The game server is not running." };
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unknown process state is no evidence against the heartbeat, which already passed its freshness check.
        }

        return health;
    }
}

public static class WrsmVersion
{
    // The release script stamps the build with the release version; local builds report the project version.
    public static string Current { get; } = Resolve();

    private static string Resolve()
    {
        var informational = typeof(WrsmVersion).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational))
        {
            return typeof(WrsmVersion).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        }

        // The SDK appends "+<commit>" source metadata; the commit is not useful in the UI.
        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? informational[..plus] : informational;
    }
}
