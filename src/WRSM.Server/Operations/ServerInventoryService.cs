using System.Diagnostics;
using WRSM.Server.Config;

namespace WRSM.Server.Operations;

public sealed class ServerInventoryService
{
    private readonly WrsmConfig _config;
    private readonly IServerProcessManager _processes;
    private readonly ServerOperationStore? _operations;
    private readonly SemaphoreSlim _configGate = new(1, 1);

    // The operation store lets removal refuse while an operation runs; without it (the store is optional only
    // for callers that have no operations at all) removal checks nothing but the process.
    public ServerInventoryService(
        WrsmConfig config,
        IServerProcessManager processes,
        ServerOperationStore? operations = null)
    {
        _config = config;
        _processes = processes;
        _operations = operations;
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
        return GetServers(_config);
    }

    private static IReadOnlyList<WrsmManagedServerConfig> GetServers(WrsmConfig config)
    {
        if (config.Servers.Count > 0)
        {
            return config.Servers;
        }

        return [WrsmConfigStore.CreateManagedServerFromActiveConfig(config)];
    }

    public WrsmManagedServerConfig? GetActiveServer()
    {
        var servers = GetServers();
        var activeServerId = GetActiveServerId(servers);
        return servers.FirstOrDefault(server => string.Equals(server.Id, activeServerId, StringComparison.Ordinal));
    }

    public WrsmManagedServerConfig? FindServer(string id)
    {
        return GetServers().FirstOrDefault(server => string.Equals(server.Id, id, StringComparison.Ordinal));
    }

    public bool ActivateServer(string id)
    {
        return ApplyActivation(_config, id);
    }

    // A copy of the live config with the server selected, for saving before the selection is applied. Returns
    // null when the server does not exist. Nothing live changes.
    public WrsmConfig? StageActivation(string id)
    {
        var staged = WrsmConfigStore.Clone(_config);
        return ApplyActivation(staged, id) ? staged : null;
    }

    private static bool ApplyActivation(WrsmConfig config, string id)
    {
        var server = GetServers(config).FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (server is null)
        {
            return false;
        }

        if (config.Servers.Count == 0)
        {
            config.Servers.Add(server);
        }

        config.ActiveServerId = server.Id;
        WrsmConfigStore.SyncActiveServerToLegacyConfig(config, server);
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

    // Edits of the server list are staged on a copy, saved, and only then applied to the live config, so one request
    // at a time goes through that sequence: a second one would stage from a list that is about to change and could
    // save over (or roll back to) the result of the first. Dispose the lease to release the gate.
    public async Task<IDisposable> AcquireConfigGateAsync(CancellationToken cancellationToken)
    {
        await _configGate.WaitAsync(cancellationToken);
        return new GateLease(_configGate);
    }

    // The live config gets the server directly. Callers that save the config stage the registration first.
    public ServerRegistrationResult RegisterServer(
        string name,
        string installDir,
        bool activate,
        out WrsmManagedServerConfig? server)
    {
        server = CreateRegistration(_config, name, installDir);
        if (server is null)
        {
            return ServerRegistrationResult.Duplicate;
        }

        ApplyRegistration(_config, server, activate);
        return ServerRegistrationResult.Registered;
    }

    // A copy of the live config with the server registered, for saving before the registration is applied. Nothing
    // live changes. A registration that duplicates an existing server has no staged config.
    public StagedRegistration StageRegistration(string name, string installDir, bool activate)
    {
        var staged = WrsmConfigStore.Clone(_config);
        var server = CreateRegistration(staged, name, installDir);
        if (server is null)
        {
            return new StagedRegistration(ServerRegistrationResult.Duplicate, null, null, activate);
        }

        ApplyRegistration(staged, server, activate);
        return new StagedRegistration(ServerRegistrationResult.Registered, staged, server, activate);
    }

    // Applies a registration that was staged and saved to the live config. The folder may have been registered by
    // someone else since the staging; that is reported as a duplicate and nothing is added twice.
    public ServerRegistrationResult CommitRegistration(StagedRegistration staged)
    {
        if (staged.Server is null)
        {
            return ServerRegistrationResult.Duplicate;
        }

        if (IsRegistered(_config, staged.Server.Id, WrsmConfigStore.NormalizePath(staged.Server.InstallDir)))
        {
            return ServerRegistrationResult.Duplicate;
        }

        ApplyRegistration(_config, WrsmConfigStore.Clone(staged.Server), staged.Activate);
        return ServerRegistrationResult.Registered;
    }

    // Whether committing the registration would change which server is selected.
    public bool RegistrationChangesSelection(StagedRegistration staged)
    {
        return staged.Config is not null &&
            !string.Equals(GetActiveServer()?.Id, staged.Config.ActiveServerId, StringComparison.Ordinal);
    }

    private static bool IsRegistered(WrsmConfig config, string id, string normalizedInstallDir)
    {
        return GetServers(config).Any(existing =>
            string.Equals(existing.Id, id, StringComparison.Ordinal) ||
            string.Equals(
                WrsmConfigStore.NormalizePath(existing.InstallDir),
                normalizedInstallDir,
                StringComparison.OrdinalIgnoreCase));
    }

    // Null when a server is already registered for the folder.
    private static WrsmManagedServerConfig? CreateRegistration(WrsmConfig config, string name, string installDir)
    {
        var normalizedInstallDir = WrsmConfigStore.NormalizePath(installDir);
        var id = WrsmConfigStore.CreateServerId(normalizedInstallDir);
        if (IsRegistered(config, id, normalizedInstallDir))
        {
            return null;
        }

        return new WrsmManagedServerConfig
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(name) ? WrsmConfigStore.DefaultServerName(normalizedInstallDir) : name.Trim(),
            InstallDir = normalizedInstallDir,
            GameLauncher = GuessGameLauncher(normalizedInstallDir),
            WindrosePlusLauncher = WrsmConfigStore.GuessWindrosePlusLauncher(normalizedInstallDir),
            WindrosePlusBaseUrl = config.WindrosePlus.BaseUrl,
            RconPassword = config.WindrosePlus.RconPassword
        };
    }

    private static void ApplyRegistration(WrsmConfig config, WrsmManagedServerConfig server, bool activate)
    {
        if (config.Servers.Count == 0)
        {
            var migrated = WrsmConfigStore.CreateManagedServerFromActiveConfig(config);
            if (!string.IsNullOrWhiteSpace(migrated.InstallDir) &&
                !string.Equals(
                    WrsmConfigStore.NormalizePath(migrated.InstallDir),
                    server.InstallDir,
                    StringComparison.OrdinalIgnoreCase))
            {
                config.Servers.Add(migrated);
            }
        }

        config.Servers.Add(server);

        if (activate || string.IsNullOrWhiteSpace(config.ActiveServerId))
        {
            config.ActiveServerId = server.Id;
            WrsmConfigStore.SyncActiveServerToLegacyConfig(config, server);
        }
    }

    // Whether the selected server may be changed (switched away from or removed) right now. Windrose runs one server per
    // PC and the automation follows the selection, so only a server that is known to be stopped, with no operation
    // running against it, may be changed: Starting, Stopping and Running count as busy, and so does Unknown (a server
    // that cannot be told apart from a stopped one, for instance one running under another account). A caller that
    // holds the operation slot itself passes operationHeldByCaller so its own slot does not count.
    public async Task<ServerChangeBlock> CheckActiveServerIdleAsync(
        bool operationHeldByCaller,
        CancellationToken cancellationToken)
    {
        if (!operationHeldByCaller && IsOperationActive())
        {
            return ServerChangeBlock.OperationInProgress;
        }

        ManagedProcessSnapshot game;
        try
        {
            game = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ServerChangeBlock.ProbeFailed;
        }

        return game.State switch
        {
            ManagedProcessState.Stopped => ServerChangeBlock.None,
            ManagedProcessState.Unknown => ServerChangeBlock.StateUnknown,
            _ => ServerChangeBlock.ServerBusy
        };
    }

    // Why a server may not be removed right now, or null when it may. Removing a server re-points the selection when it
    // is the active one, so an operation (restart, update, restore) running against the selected install blocks removing
    // any server, and a selected server that is not known to be stopped cannot be removed at all. An operation the caller
    // holds itself (operationHeldByCaller) is not counted.
    public async Task<ServerRemovalResult?> CheckRemovalAsync(
        string id,
        bool operationHeldByCaller,
        CancellationToken cancellationToken = default)
    {
        var servers = GetServers();
        var server = servers.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (server is null)
        {
            return ServerRemovalResult.NotFound;
        }

        if (!operationHeldByCaller && IsOperationActive())
        {
            return ServerRemovalResult.OperationInProgress;
        }

        if (!string.Equals(server.Id, GetActiveServerId(_config, servers), StringComparison.Ordinal))
        {
            return null;
        }

        var block = await CheckActiveServerIdleAsync(operationHeldByCaller: true, cancellationToken);
        if (block != ServerChangeBlock.None)
        {
            return block switch
            {
                ServerChangeBlock.StateUnknown => ServerRemovalResult.ActiveServerStateUnknown,
                ServerChangeBlock.ProbeFailed => ServerRemovalResult.StateProbeFailed,
                _ => ServerRemovalResult.ActiveServerRunning
            };
        }

        // The probe takes time; an operation may have started meanwhile.
        return !operationHeldByCaller && IsOperationActive() ? ServerRemovalResult.OperationInProgress : null;
    }

    // A copy of the live config without the server, for saving before the removal is applied. Returns null when the
    // server does not exist. Nothing live changes.
    public WrsmConfig? StageRemoval(string id)
    {
        var staged = WrsmConfigStore.Clone(_config);
        return ApplyRemoval(staged, id) ? staged : null;
    }

    // Applies a removal that was staged and saved to the live config.
    public bool RemoveServer(string id)
    {
        return ApplyRemoval(_config, id);
    }

    private static bool ApplyRemoval(WrsmConfig config, string id)
    {
        var servers = GetServers(config).ToList();
        var server = servers.FirstOrDefault(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (server is null)
        {
            return false;
        }

        var active = string.Equals(server.Id, GetActiveServerId(config, servers), StringComparison.Ordinal);
        if (config.Servers.Count == 0)
        {
            config.Servers.AddRange(servers);
        }

        config.Servers.RemoveAll(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
        if (!active)
        {
            return true;
        }

        var next = config.Servers.FirstOrDefault();
        if (next is not null)
        {
            config.ActiveServerId = next.Id;
            WrsmConfigStore.SyncActiveServerToLegacyConfig(config, next);
            return true;
        }

        config.ActiveServerId = "";
        config.Operations.GameDirectory = "";
        config.Operations.GameLauncher = "";
        config.Operations.WindrosePlusLauncher = "";
        return true;
    }

    private bool IsOperationActive()
    {
        return _operations?.GetState().ActiveOperation is not null;
    }

    private static ManagedProcessSnapshot UnknownProcess(ManagedProcessKind kind, string detail)
    {
        return new ManagedProcessSnapshot(kind, ManagedProcessState.Unknown, null, detail);
    }

    // The id of the selected server in the live config, with the same fallbacks the inventory uses.
    public static string ResolveActiveServerId(WrsmConfig config)
    {
        return GetActiveServerId(config, GetServers(config));
    }

    private string GetActiveServerId(IReadOnlyList<WrsmManagedServerConfig> servers)
    {
        return GetActiveServerId(_config, servers);
    }

    private static string GetActiveServerId(WrsmConfig config, IReadOnlyList<WrsmManagedServerConfig> servers)
    {
        if (servers.Any(server => string.Equals(server.Id, config.ActiveServerId, StringComparison.Ordinal)))
        {
            return config.ActiveServerId;
        }

        return servers.FirstOrDefault()?.Id ?? "";
    }

    private sealed class GateLease : IDisposable
    {
        private SemaphoreSlim? _gate;

        public GateLease(SemaphoreSlim gate)
        {
            _gate = gate;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _gate, null)?.Release();
        }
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
    ActiveServerRunning,
    ActiveServerStateUnknown,
    StateProbeFailed,
    OperationInProgress
}

// Why the selected server cannot be switched away from or removed right now.
public enum ServerChangeBlock
{
    None,
    OperationInProgress,
    ServerBusy,
    StateUnknown,
    ProbeFailed
}

// A registration prepared on a copy of the config: Config is that copy (null for a duplicate) and Server the entry that
// was added to it. Committing applies the same entry to the live config once the copy has been saved.
public sealed record StagedRegistration(
    ServerRegistrationResult Result,
    WrsmConfig? Config,
    WrsmManagedServerConfig? Server,
    bool Activate);
