using System.IO.Compression;
using WRSM.Server.Config;

namespace WRSM.Server.Operations;

public interface ISteamCmdInstaller
{
    Task<string> EnsureInstalledAsync(Action<string> log, CancellationToken cancellationToken = default);
}

public interface ISteamCmdArchiveDownloader
{
    Task DownloadAsync(string destinationPath, CancellationToken cancellationToken = default);
}

public sealed class SteamCmdInstaller : ISteamCmdInstaller
{
    private readonly WrsmConfig _config;
    private readonly ISteamCmdArchiveDownloader _downloader;
    private readonly WrsmConfigStore? _configStore;

    public SteamCmdInstaller(
        WrsmConfig config,
        ISteamCmdArchiveDownloader downloader,
        WrsmConfigStore? configStore = null)
    {
        _config = config;
        _downloader = downloader;
        _configStore = configStore;
    }

    public async Task<string> EnsureInstalledAsync(Action<string> log, CancellationToken cancellationToken = default)
    {
        var configuredPath = _config.Operations.SteamCmdPath;
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
        {
            SteamCmdLock.ThrowIfClosed(configuredPath);
            log($"SteamCMD ready at {configuredPath}.");
            return configuredPath;
        }

        var steamCmdPath = ResolveInstallPath(configuredPath);
        var installDirectory = Path.GetDirectoryName(steamCmdPath);
        if (string.IsNullOrWhiteSpace(installDirectory))
        {
            throw new InvalidOperationException("SteamCMD install directory could not be resolved.");
        }

        Directory.CreateDirectory(installDirectory);
        var archivePath = Path.Combine(installDirectory, $"steamcmd-{Guid.NewGuid():N}.zip");
        try
        {
            log($"Installing SteamCMD to {installDirectory}.");
            await _downloader.DownloadAsync(archivePath, cancellationToken);
            ZipFile.ExtractToDirectory(archivePath, installDirectory, overwriteFiles: true);

            if (!File.Exists(steamCmdPath))
            {
                throw new InvalidOperationException("SteamCMD archive did not contain steamcmd.exe.");
            }

            _config.Operations.SteamCmdPath = steamCmdPath;
            if (_configStore is not null)
            {
                await _configStore.SaveAsync(_config, cancellationToken);
            }

            log($"SteamCMD ready at {steamCmdPath}.");
            return steamCmdPath;
        }
        finally
        {
            if (File.Exists(archivePath))
            {
                File.Delete(archivePath);
            }
        }
    }

    private static string ResolveInstallPath(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) &&
            Path.GetFileName(configuredPath).Equals("steamcmd.exe", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(configuredPath);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(AppContext.BaseDirectory, "wrsm_data")
            : Path.Combine(localAppData, "WRSM");
        return Path.Combine(root, "steamcmd", "steamcmd.exe");
    }
}

public sealed class SteamCmdArchiveDownloader : ISteamCmdArchiveDownloader
{
    private static readonly Uri SteamCmdWindowsArchive =
        new("https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip", UriKind.Absolute);

    // The archive is a few megabytes. HttpClient's own timeout ends once the headers arrive, so a body that stalls
    // would hold the server operation slot forever without this limit on the whole download.
    internal static readonly TimeSpan DefaultDownloadTimeout = TimeSpan.FromMinutes(10);

    private readonly HttpClient _httpClient;
    private readonly TimeSpan _downloadTimeout;

    public SteamCmdArchiveDownloader(HttpClient httpClient)
        : this(httpClient, DefaultDownloadTimeout)
    {
    }

    internal SteamCmdArchiveDownloader(HttpClient httpClient, TimeSpan downloadTimeout)
    {
        _httpClient = httpClient;
        _downloadTimeout = downloadTimeout;
    }

    public async Task DownloadAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_downloadTimeout);
        try
        {
            using var response = await _httpClient.GetAsync(SteamCmdWindowsArchive, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            response.EnsureSuccessStatusCode();

            await using var source = await response.Content.ReadAsStreamAsync(deadline.Token);
            await using var destination = File.Create(destinationPath);
            await source.CopyToAsync(destination, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The SteamCMD download did not finish within {WindowsServerProcessManager.FormatDuration(_downloadTimeout)}.");
        }
    }
}
