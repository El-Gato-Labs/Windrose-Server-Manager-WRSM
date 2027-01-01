using WRSM.Server.Config;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Operations;

public sealed class CapabilityService
{
    public const string AnnounceCapability = "players.announce";

    private readonly WrsmConfig _config;
    private readonly IWindrosePlusCommandCatalog _catalog;

    public CapabilityService(WrsmConfig config, IWindrosePlusCommandCatalog catalog)
    {
        _config = config;
        _catalog = catalog;
    }

    public async Task<IReadOnlyList<Capability>> GetCapabilitiesAsync(CancellationToken cancellationToken)
    {
        var gameLauncherAvailable = File.Exists(_config.Operations.GameLauncher);
        var steamCmdAvailable = string.IsNullOrWhiteSpace(_config.Operations.SteamCmdPath) ||
            File.Exists(_config.Operations.SteamCmdPath);
        var windrosePlusAvailable = !string.IsNullOrWhiteSpace(_config.WindrosePlus.BaseUrl);
        var announce = windrosePlusAvailable
            ? await _catalog.GetBroadcastAsync(cancellationToken)
            : null;

        return new[]
        {
            Create("server.lifecycle.start", gameLauncherAvailable, "WRSM", gameLauncherAvailable ? "Configured" : "Game launcher is missing"),
            Create("server.lifecycle.stop", true, "WRSM", "Configured"),
            Create("server.lifecycle.update", steamCmdAvailable, "SteamCMD", File.Exists(_config.Operations.SteamCmdPath) ? "Configured" : "Will install automatically"),
            Create("watchdog.manage", true, "WRSM", "Configured"),
            CreateWindrosePlus("players.inspect.position", windrosePlusAvailable, "WindrosePlus RCON", "wp.pos"),
            CreateWindrosePlus("players.inspect.health", windrosePlusAvailable, "WindrosePlus RCON", "wp.health"),
            CreateWindrosePlus("players.speed.set", windrosePlusAvailable, "WindrosePlus RCON", "wp.speed"),
            announce is null
                ? Create(AnnounceCapability, false, "WindrosePlus RCON", "WindrosePlus unavailable")
                : Create(AnnounceCapability, announce.Available, "WindrosePlus RCON", announce.Reason),
            CreateWindrosePlus("map.read", windrosePlusAvailable, "WindrosePlus API", "/api/livemap"),
            CreateWindrosePlus("map.generate", windrosePlusAvailable, "WindrosePlus RCON", "wp.mapgen"),
            Create("logs.audit.read", true, "WRSM", "Configured"),
            CreateWindrosePlus("console.rcon.execute", windrosePlusAvailable, "WindrosePlus API", "/api/rcon")
        };
    }

    private static Capability CreateWindrosePlus(string name, bool available, string source, string reason)
    {
        return Create(name, available, source, available ? reason : "WindrosePlus unavailable");
    }

    private static Capability Create(
        string name,
        bool available,
        string source,
        string reason)
    {
        return new Capability(name, available, source, reason);
    }
}
