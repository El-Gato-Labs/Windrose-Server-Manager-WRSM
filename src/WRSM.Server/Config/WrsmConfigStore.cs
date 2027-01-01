using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Net;
using System.Net.Sockets;

namespace WRSM.Server.Config;

public class WrsmConfigStore
{
    public const int FirstRunPortMin = 18000;
    public const int FirstRunPortMax = 18999;
    private const int FirstRunPortAttempts = 64;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _path;
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    public WrsmConfigStore(string path)
    {
        _path = path;
    }

    public virtual async Task<WrsmConfig> LoadOrCreateAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path))
        {
            var generated = new WrsmConfig
            {
                Server = new WrsmServerConfig
                {
                    Port = CreateFirstRunPort(),
                    BindAddress = "127.0.0.1"
                },
                Auth = new WrsmAuthConfig { Enabled = false }
            };
            await SaveAsync(generated, cancellationToken);
            return generated;
        }

        await using var stream = File.OpenRead(_path);
        var config = await JsonSerializer.DeserializeAsync<WrsmConfig>(stream, JsonOptions, cancellationToken);
        return EnsureDefaults(config ?? new WrsmConfig());
    }

    public virtual async Task SaveAsync(WrsmConfig config, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        // Settings, server switches and the watchdog toggle can save concurrently; serialize them and give each
        // write its own temp file so two saves never interleave into one file.
        await _saveLock.WaitAsync(cancellationToken);
        var tempPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, config, JsonOptions, cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            _saveLock.Release();
        }
    }

    public static T Clone<T>(T value)
        where T : class
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        return JsonSerializer.Deserialize<T>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Could not clone {typeof(T).Name}.");
    }

    private static WrsmConfig EnsureDefaults(WrsmConfig config)
    {
        config.Server ??= new WrsmServerConfig();
        config.Auth ??= new WrsmAuthConfig();
        config.WindrosePlus ??= new WindrosePlusConfig();
        config.WindroseCompanion ??= new WindroseCompanionConfig();
        config.LiveMapRelay ??= new WrsmLiveMapRelayConfig();
        config.Operations ??= new WrsmOperationsConfig();
        config.Operations.Watchdog ??= new WrsmWatchdogConfig();
        config.Operations.ScheduledRestart ??= new WrsmScheduledRestartConfig();
        config.Backups ??= new WrsmBackupsConfig();
        config.Alerts ??= new WrsmAlertsConfig();
        config.Updates ??= new WrsmUpdatesConfig();
        if (!config.Auth.Enabled)
        {
            config.Auth.FirstRunPassword = null;
            config.Auth.PasswordHash = "";
        }

        config.Servers ??= [];
        NormalizeManagedServers(config);
        return config;
    }

    private static void NormalizeManagedServers(WrsmConfig config)
    {
        foreach (var server in config.Servers)
        {
            server.InstallDir = NormalizePath(server.InstallDir);
            server.GameLauncher = NormalizeGameLauncher(server.InstallDir, server.GameLauncher);
            server.WindrosePlusLauncher = NormalizePath(server.WindrosePlusLauncher);
            RefreshWindrosePlusLauncher(server);
            if (string.IsNullOrWhiteSpace(server.Id))
            {
                server.Id = CreateServerId(server.InstallDir);
            }

            if (string.IsNullOrWhiteSpace(server.Name))
            {
                server.Name = DefaultServerName(server.InstallDir);
            }
        }

        if (config.Servers.Count == 0 && !string.IsNullOrWhiteSpace(config.Operations.GameDirectory))
        {
            config.Servers.Add(CreateManagedServerFromActiveConfig(config));
        }

        if (config.Servers.Count > 0 && string.IsNullOrWhiteSpace(config.ActiveServerId))
        {
            config.ActiveServerId = config.Servers[0].Id;
        }

        var active = config.Servers.FirstOrDefault(server =>
            string.Equals(server.Id, config.ActiveServerId, StringComparison.Ordinal));
        if (active is not null)
        {
            SyncActiveServerToLegacyConfig(config, active);
        }
    }

    public static WrsmManagedServerConfig CreateManagedServerFromActiveConfig(WrsmConfig config)
    {
        var installDir = NormalizePath(config.Operations.GameDirectory);
        var server = new WrsmManagedServerConfig
        {
            Id = CreateServerId(installDir),
            Name = DefaultServerName(installDir),
            InstallDir = installDir,
            GameLauncher = NormalizeGameLauncher(installDir, config.Operations.GameLauncher),
            WindrosePlusLauncher = NormalizePath(config.Operations.WindrosePlusLauncher),
            WindrosePlusBaseUrl = config.WindrosePlus.BaseUrl,
            RconPassword = config.WindrosePlus.RconPassword
        };
        RefreshWindrosePlusLauncher(server);
        return server;
    }

    // The WindrosePlus dashboard launcher found in an install, or "" when there is none. The launcher WindrosePlus's own
    // installer generates comes first; the other two are the spellings earlier WRSM installers configured, the in-install
    // windrose_plus layout ahead of a separate WindrosePlus folder.
    public static string GuessWindrosePlusLauncher(string installDir)
    {
        if (string.IsNullOrWhiteSpace(installDir))
        {
            return "";
        }

        var candidates = new[]
        {
            Path.Combine(installDir, "windrose_plus", "start_dashboard.bat"),
            Path.Combine(installDir, "windrose_plus", "server", "start_windrose_plus.bat"),
            Path.Combine(installDir, "WindrosePlus", "start_windrose_plus.bat")
        };

        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    // WindrosePlus is often installed after the server was registered, so a launcher that is blank, or whose file is
    // gone, is looked for again. A launcher that exists is never replaced, and a missing one is kept when nothing is
    // found (its drive may only be offline). Returns true when the launcher changed.
    public static bool RefreshWindrosePlusLauncher(WrsmManagedServerConfig server)
    {
        if (!NeedsWindrosePlusLauncher(server.WindrosePlusLauncher))
        {
            return false;
        }

        var guessed = GuessWindrosePlusLauncher(server.InstallDir);
        if (string.IsNullOrWhiteSpace(guessed) ||
            string.Equals(guessed, server.WindrosePlusLauncher, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        server.WindrosePlusLauncher = guessed;
        return true;
    }

    // The same, for the live configuration just before the dashboard is started: the active server's launcher and its
    // registered entry are updated in memory. Returns true when the launcher changed.
    public static bool RefreshActiveWindrosePlusLauncher(WrsmConfig config)
    {
        if (!NeedsWindrosePlusLauncher(config.Operations.WindrosePlusLauncher))
        {
            return false;
        }

        var guessed = GuessWindrosePlusLauncher(config.Operations.GameDirectory);
        if (string.IsNullOrWhiteSpace(guessed) ||
            string.Equals(guessed, config.Operations.WindrosePlusLauncher, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        config.Operations.WindrosePlusLauncher = guessed;
        var active = config.Servers?.FirstOrDefault(server =>
            string.Equals(server.Id, config.ActiveServerId, StringComparison.Ordinal));
        if (active is not null && NeedsWindrosePlusLauncher(active.WindrosePlusLauncher))
        {
            active.WindrosePlusLauncher = guessed;
        }

        return true;
    }

    private static bool NeedsWindrosePlusLauncher(string? launcher)
    {
        return string.IsNullOrWhiteSpace(launcher) || !File.Exists(launcher);
    }

    public static void SyncActiveServerToLegacyConfig(WrsmConfig config, WrsmManagedServerConfig server)
    {
        if (!string.IsNullOrWhiteSpace(server.InstallDir))
        {
            config.Operations.GameDirectory = server.InstallDir;
        }

        // Launchers always follow the selected server: keeping the previous server's value would point
        // start/stop and process ownership at another install.
        server.GameLauncher = NormalizeGameLauncher(server.InstallDir, server.GameLauncher);
        config.Operations.GameLauncher = server.GameLauncher;
        config.Operations.WindrosePlusLauncher = server.WindrosePlusLauncher;

        if (!string.IsNullOrWhiteSpace(server.WindrosePlusBaseUrl))
        {
            config.WindrosePlus.BaseUrl = server.WindrosePlusBaseUrl;
        }

        if (!string.IsNullOrWhiteSpace(server.RconPassword))
        {
            config.WindrosePlus.RconPassword = server.RconPassword;
        }
    }

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "";
        }

        var trimmed = path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try
        {
            return Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return trimmed;
        }
    }

    private static string NormalizeGameLauncher(string installDir, string launcherPath)
    {
        var normalizedInstallDir = NormalizePath(installDir);
        var normalizedLauncher = NormalizePath(launcherPath);
        if (string.IsNullOrWhiteSpace(normalizedInstallDir))
        {
            return normalizedLauncher;
        }

        foreach (var candidate in PreferredServerLaunchers(normalizedInstallDir))
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return normalizedLauncher;
    }

    private static IEnumerable<string> PreferredServerLaunchers(string installDir)
    {
        yield return Path.Combine(installDir, "R5", "Binaries", "Win64", "WindroseServer-Win64-Shipping.exe");
        yield return Path.Combine(installDir, "WindroseServer.exe");
        yield return Path.Combine(installDir, "StartWindrosePlusServer.bat");
    }

    public static string DefaultServerName(string installDir)
    {
        var name = Path.GetFileName(NormalizePath(installDir));
        return string.IsNullOrWhiteSpace(name) ? "Windrose Dedicated Server" : name;
    }

    public static string CreateServerId(string installDir)
    {
        var source = string.IsNullOrWhiteSpace(installDir) ? "primary" : installDir.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return "srv-" + Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    private static int CreateFirstRunPort()
    {
        for (var attempt = 0; attempt < FirstRunPortAttempts; attempt++)
        {
            var candidate = RandomNumberGenerator.GetInt32(FirstRunPortMin, FirstRunPortMax + 1);
            if (IsLoopbackPortAvailable(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException($"Could not find an available WRSM port in {FirstRunPortMin}-{FirstRunPortMax}.");
    }

    private static bool IsLoopbackPortAvailable(int port)
    {
        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            listener?.Stop();
        }
    }
}
