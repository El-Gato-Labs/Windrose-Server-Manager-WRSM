using WRSM.Server.Config;

namespace WRSM.Server.Operations;

public sealed class CapabilityService
{
    private readonly WrsmConfig _config;

    public CapabilityService(WrsmConfig config)
    {
        _config = config;
    }

    public IReadOnlyList<Capability> GetCapabilities()
    {
        var gameLauncherAvailable = File.Exists(_config.Operations.GameLauncher);
        var steamCmdAvailable = string.IsNullOrWhiteSpace(_config.Operations.SteamCmdPath) ||
            File.Exists(_config.Operations.SteamCmdPath);
        var windrosePlusAvailable = !string.IsNullOrWhiteSpace(_config.WindrosePlus.BaseUrl);

        return new[]
        {
            Create("server.lifecycle.start", gameLauncherAvailable, "WRSM", gameLauncherAvailable ? "Configured" : "Game launcher is missing"),
            Create("server.lifecycle.stop", true, "WRSM", "Configured"),
            Create("server.lifecycle.update", steamCmdAvailable, "SteamCMD", File.Exists(_config.Operations.SteamCmdPath) ? "Configured" : "Will install automatically"),
            Create("watchdog.manage", true, "WRSM", "Configured"),
            CreateWindrosePlus("players.inspect.position", windrosePlusAvailable, "WindrosePlus RCON", "wp.pos"),
            CreateWindrosePlus("players.inspect.health", windrosePlusAvailable, "WindrosePlus RCON", "wp.health"),
            CreateWindrosePlus("players.speed.set", windrosePlusAvailable, "WindrosePlus RCON", "wp.speed"),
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
