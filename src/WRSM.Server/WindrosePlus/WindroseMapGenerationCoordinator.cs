using System.Diagnostics;
using WRSM.Server.Audit;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

public interface IWindroseMapGenerationCoordinator
{
    Task<WindroseMapGenerationResult> EnsureSelectedServerMapAsync(
        string actor,
        string reason,
        CancellationToken cancellationToken = default);
}

public sealed class WindroseMapGenerationCoordinator : IWindroseMapGenerationCoordinator
{
    private static readonly TimeSpan RetryWindow = TimeSpan.FromMinutes(2);
    // A failed attempt is not retried sooner than this, so a dashboard that cannot start map generation is never polled.
    private static readonly TimeSpan FailureRetryWindow = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly Dictionary<string, MapGenerationAttempt> _attempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly WrsmConfig _config;
    private readonly IWindrosePlusDataFiles _dataFiles;
    private readonly IWindrosePlusClient _windrose;
    private readonly AuditLog _audit;

    public WindroseMapGenerationCoordinator(
        WrsmConfig config,
        IWindrosePlusDataFiles dataFiles,
        IWindrosePlusClient windrose,
        AuditLog audit)
    {
        _config = config;
        _dataFiles = dataFiles;
        _windrose = windrose;
        _audit = audit;
    }

    public async Task<WindroseMapGenerationResult> EnsureSelectedServerMapAsync(
        string actor,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var installDir = WrsmConfigStore.NormalizePath(_config.Operations.GameDirectory);
        if (string.IsNullOrWhiteSpace(installDir))
        {
            return WindroseMapGenerationResult.Skipped("No selected server.");
        }

        if (_dataFiles.ReadMapInfo() is not null)
        {
            return WindroseMapGenerationResult.Skipped("Generated map already exists.");
        }

        Task<WindroseMapGenerationResult> generation;
        lock (_gate)
        {
            if (_dataFiles.ReadMapInfo() is not null)
            {
                return WindroseMapGenerationResult.Skipped("Generated map already exists.");
            }

            if (_attempts.TryGetValue(installDir, out var existing))
            {
                if (existing.InFlight is { IsCompleted: false })
                {
                    return WindroseMapGenerationResult.InProgress("Map generation is already running.");
                }

                var retryWindow = existing.LastSucceeded ? RetryWindow : FailureRetryWindow;
                if (DateTimeOffset.UtcNow - existing.LastAttempt < retryWindow)
                {
                    return WindroseMapGenerationResult.Throttled("Map generation was already requested recently.");
                }
            }

            generation = GenerateAsync(installDir, actor, reason, cancellationToken);
            _attempts[installDir] = new MapGenerationAttempt(DateTimeOffset.UtcNow, LastSucceeded: false, generation);
        }

        return await generation;
    }

    private async Task<WindroseMapGenerationResult> GenerateAsync(
        string installDir,
        string actor,
        string reason,
        CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        RconResult mapgen;
        RconResult mapexport = new(false, "Map export skipped because map generation did not start.");
        try
        {
            mapgen = await _windrose.SendRconAsync("wp.mapgen", cancellationToken);
            if (mapgen.Success)
            {
                mapexport = await _windrose.SendRconAsync("wp.mapexport", cancellationToken);
            }
        }
        catch (Exception ex)
        {
            mapgen = new RconResult(false, string.IsNullOrWhiteSpace(ex.Message)
                ? $"RCON request failed: {ex.GetType().Name}"
                : $"RCON request failed: {ex.Message}");
        }
        finally
        {
            watch.Stop();
        }

        var success = mapgen.Success;
        var message = mapexport.Success
            ? $"{mapgen.Message}; {mapexport.Message}"
            : $"{mapgen.Message}; export: {mapexport.Message}";
        await _audit.AppendAsync(
            new AuditEntry(
                DateTimeOffset.UtcNow,
                string.IsNullOrWhiteSpace(actor) ? "wrsm" : actor,
                "map.generate.auto",
                installDir,
                success,
                $"{reason}: {message}",
                watch.ElapsedMilliseconds),
            cancellationToken);

        lock (_gate)
        {
            if (_attempts.TryGetValue(installDir, out var existing))
            {
                _attempts[installDir] = existing with { LastSucceeded = success, InFlight = null };
            }
        }

        return success
            ? WindroseMapGenerationResult.Started(message)
            : WindroseMapGenerationResult.Failed(message);
    }

    private sealed record MapGenerationAttempt(
        DateTimeOffset LastAttempt,
        bool LastSucceeded,
        Task<WindroseMapGenerationResult>? InFlight);
}

public sealed record WindroseMapGenerationResult(string State, string Message)
{
    public static WindroseMapGenerationResult Started(string message) => new("started", message);

    public static WindroseMapGenerationResult Failed(string message) => new("failed", message);

    public static WindroseMapGenerationResult Skipped(string message) => new("skipped", message);

    public static WindroseMapGenerationResult InProgress(string message) => new("in-progress", message);

    public static WindroseMapGenerationResult Throttled(string message) => new("throttled", message);
}
