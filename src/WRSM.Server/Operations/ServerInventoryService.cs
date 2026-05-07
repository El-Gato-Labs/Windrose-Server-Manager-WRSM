using System.Diagnostics;
using WRSM.Server.Config;

namespace WRSM.Server.Operations;

public sealed class ServerInventoryService
{
    private readonly WrsmConfig _config;
    private readonly IServerProcessManager _processes;

    public ServerInventoryService(WrsmConfig config, IServerProcessManager processes)
    {
        _config = config;
        _processes = processes;
    }

    public async Task<ServerInventorySnapshot> GetInventoryAsync(CancellationToken cancellationToken = default)
    {
        var servers = GetServers();
        var activeServerId = GetActiveServerId(servers);
        var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        var windrosePlus = await _processes.GetProcessAsync(ManagedProcessKind.WindrosePlusDashboard, cancellationToken);

        return new ServerInventorySnapshot(
            activeServerId,
            servers.Select(server =>
            {
                var active = string.Equals(server.Id, activeServerId, StringComparison.Ordinal);
                return new ServerCardSnapshot(
                    server.Id,
                    server.Name,
                    server.InstallDir,
                    active,
                    server.AutoStartOnAppLaunch,
                    active ? game : UnknownProcess(ManagedProcessKind.Game, "Select this server to inspect its process state."),
                    active ? windrosePlus : UnknownProcess(ManagedProcessKind.WindrosePlusDashboard, "Select this server to inspect WindrosePlus."),
                    HasWindrosePlus(server),
                    !string.IsNullOrWhiteSpace(server.RconPassword) || !string.IsNullOrWhiteSpace(_config.WindrosePlus.RconPassword),
                    Directory.Exists(server.InstallDir));
            }).ToArray());
    }

    public IReadOnlyList<WrsmManagedServerConfig> GetServers()
    {
        if (_config.Servers.Count > 0)
        {
            return _config.Servers;
        }

        return [WrsmConfigStore.CreateManagedServerFromActiveConfig(_config)];
    }

    public WrsmManagedServerConfig? FindServer(string id)
    {
        return GetServers().FirstOrDefault(server => string.Equals(server.Id, id, StringComparison.Ordinal));
    }

    public bool ActivateServer(string id)
    {
        var server = FindServer(id);
        if (server is null)
        {
            return false;
        }

        if (_config.Servers.Count == 0)
        {
            _config.Servers.Add(server);
        }

        _config.ActiveServerId = server.Id;
        WrsmConfigStore.SyncActiveServerToLegacyConfig(_config, server);
        return true;
    }

    public bool SetAutoStart(string id, bool enabled)
    {
        var server = FindServer(id);
        if (server is null)
        {
            return false;
        }

        if (_config.Servers.Count == 0)
        {
            _config.Servers.Add(server);
            _config.ActiveServerId = server.Id;
        }

        server.AutoStartOnAppLaunch = enabled;
        return true;
    }

    public ServerRegistrationResult RegisterServer(
        string name,
        string installDir,
        bool activate,
        out WrsmManagedServerConfig? server)
    {
        server = null;
        var normalizedInstallDir = WrsmConfigStore.NormalizePath(installDir);
        var id = WrsmConfigStore.CreateServerId(normalizedInstallDir);
        if (GetServers().Any(existing =>
                string.Equals(existing.Id, id, StringComparison.Ordinal) ||
                string.Equals(
                    WrsmConfigStore.NormalizePath(existing.InstallDir),
                    normalizedInstallDir,
                    StringComparison.OrdinalIgnoreCase)))
        {
            return ServerRegistrationResult.Duplicate;
        }

        if (_config.Servers.Count == 0)
        {
            var migrated = WrsmConfigStore.CreateManagedServerFromActiveConfig(_config);
            if (!string.IsNullOrWhiteSpace(migrated.InstallDir) &&
                !string.Equals(
                    WrsmConfigStore.NormalizePath(migrated.InstallDir),
                    normalizedInstallDir,
                    StringComparison.OrdinalIgnoreCase))
            {
                _config.Servers.Add(migrated);
            }
        }

        server = new WrsmManagedServerConfig
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(name) ? WrsmConfigStore.DefaultServerName(normalizedInstallDir) : name.Trim(),
            InstallDir = normalizedInstallDir,
            GameLauncher = GuessGameLauncher(normalizedInstallDir),
            WindrosePlusLauncher = GuessWindrosePlusLauncher(normalizedInstallDir),
            WindrosePlusBaseUrl = _config.WindrosePlus.BaseUrl,
            RconPassword = _config.WindrosePlus.RconPassword
        };
        _config.Servers.Add(server);

        if (activate || string.IsNullOrWhiteSpace(_config.ActiveServerId))
        {
            _config.ActiveServerId = server.Id;
            WrsmConfigStore.SyncActiveServerToLegacyConfig(_config, server);
        }

        return ServerRegistrationResult.Registered;
    }

    public async Task<ServerRemovalResult> RemoveServerAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        var servers = GetServers().ToList();
        var server = servers.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (server is null)
        {
            return ServerRemovalResult.NotFound;
        }

        var active = string.Equals(server.Id, GetActiveServerId(servers), StringComparison.Ordinal);
        if (active)
        {
            var game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
            if (game.State == ManagedProcessState.Running)
            {
                return ServerRemovalResult.ActiveServerRunning;
            }
        }

        if (_config.Servers.Count == 0)
        {
            _config.Servers.AddRange(servers);
        }

        _config.Servers.RemoveAll(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (!active)
        {
            return ServerRemovalResult.Removed;
        }

        var next = _config.Servers.FirstOrDefault();
        if (next is not null)
        {
            _config.ActiveServerId = next.Id;
            WrsmConfigStore.SyncActiveServerToLegacyConfig(_config, next);
            return ServerRemovalResult.Removed;
        }

        _config.ActiveServerId = "";
        _config.Operations.GameDirectory = "";
        _config.Operations.GameLauncher = "";
        _config.Operations.WindrosePlusLauncher = "";
        return ServerRemovalResult.Removed;
    }

    private static ManagedProcessSnapshot UnknownProcess(ManagedProcessKind kind, string detail)
    {
        return new ManagedProcessSnapshot(kind, ManagedProcessState.Unknown, null, detail);
    }

    private string GetActiveServerId(IReadOnlyList<WrsmManagedServerConfig> servers)
    {
        if (servers.Any(server => string.Equals(server.Id, _config.ActiveServerId, StringComparison.Ordinal)))
        {
            return _config.ActiveServerId;
        }

        return servers.FirstOrDefault()?.Id ?? "";
    }

    private bool HasWindrosePlus(WrsmManagedServerConfig server)
    {
        return !string.IsNullOrWhiteSpace(server.WindrosePlusBaseUrl)
            || !string.IsNullOrWhiteSpace(_config.WindrosePlus.BaseUrl)
            || File.Exists(server.WindrosePlusLauncher)
            || File.Exists(_config.Operations.WindrosePlusLauncher);
    }

    private static string GuessGameLauncher(string installDir)
    {
        var candidates = new[]
        {
            Path.Combine(installDir, "R5", "Binaries", "Win64", "WindroseServer-Win64-Shipping.exe"),
            Path.Combine(installDir, "WindroseServer.exe"),
            Path.Combine(installDir, "StartWindrosePlusServer.bat")
        };

        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    private static string GuessWindrosePlusLauncher(string installDir)
    {
        var candidates = new[]
        {
            Path.Combine(installDir, "windrose_plus", "server", "start_windrose_plus.bat"),
            Path.Combine(installDir, "WindrosePlus", "start_windrose_plus.bat")
        };

        return candidates.FirstOrDefault(File.Exists) ?? "";
    }
}

public interface IServerFolderOpener
{
    bool TryOpen(string path);
}

public sealed class ServerFolderOpener : IServerFolderOpener
{
    public bool TryOpen(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return false;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{path}\"",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Normal
        })?.Dispose();
        return true;
    }
}

public sealed record ServerInventorySnapshot(
    string ActiveServerId,
    IReadOnlyList<ServerCardSnapshot> Servers);

public sealed record ServerCardSnapshot(
    string Id,
    string Name,
    string InstallDir,
    bool IsActive,
    bool AutoStartOnAppLaunch,
    ManagedProcessSnapshot Game,
    ManagedProcessSnapshot WindrosePlusDashboard,
    bool WindrosePlusActive,
    bool RconConfigured,
    bool InstallDirectoryExists);

public enum ServerRegistrationResult
{
    Registered,
    Duplicate
}

public enum ServerRemovalResult
{
    Removed,
    NotFound,
    ActiveServerRunning
}
