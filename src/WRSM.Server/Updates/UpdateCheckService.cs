using WRSM.Server.Alerts;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Updates;

// Installed is null when it could not be determined, Latest when the last check failed or none has run; Error says why.
public sealed record UpdateComponent(string? Installed, string? Latest, bool UpdateAvailable, string? Error);

public sealed record UpdateStatus(UpdateComponent Game, UpdateComponent WindrosePlus, DateTimeOffset? CheckedAt, bool Checking);

// Looks for a newer game build and a newer WindrosePlus. It only reports: installing stays an admin's decision (or the
// scheduled restart's "update first").
public sealed class UpdateCheckService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan OperationPollInterval = TimeSpan.FromMilliseconds(250);

    private readonly WrsmConfig _config;
    private readonly IUpdateSources _sources;
    private readonly IWindrosePlusDataFiles _dataFiles;
    private readonly ServerOperationStore _operations;
    private readonly AlertService _alerts;
    private readonly ILogger<UpdateCheckService> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _checkLock = new(1, 1);
    private readonly object _gate = new();

    private string? _latestGame;
    private string? _gameError;
    private string? _latestWindrosePlus;
    private string? _windrosePlusError;
    private DateTimeOffset? _checkedAt;
    private bool _checking;
    private string? _announcedGame;
    private string? _announcedWindrosePlus;

    public UpdateCheckService(
        WrsmConfig config,
        IUpdateSources sources,
        IWindrosePlusDataFiles dataFiles,
        ServerOperationStore operations,
        AlertService alerts,
        ILogger<UpdateCheckService> logger,
        TimeProvider? timeProvider = null)
    {
        _config = config;
        _sources = sources;
        _dataFiles = dataFiles;
        _operations = operations;
        _alerts = alerts;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    // The installed versions are read now, so the answer is right directly after an update or a server switch.
    public UpdateStatus GetStatus()
    {
        var installedGame = SteamManifest.ReadInstalledBuildId(_config.Operations.GameDirectory, _config.Operations.SteamAppId);
        var installedWindrosePlus = ReadInstalledWindrosePlus();
        lock (_gate)
        {
            return new UpdateStatus(
                new UpdateComponent(installedGame, _latestGame, IsNewerBuild(installedGame, _latestGame), _gameError),
                new UpdateComponent(
                    installedWindrosePlus,
                    _latestWindrosePlus,
                    IsNewerVersion(installedWindrosePlus, _latestWindrosePlus),
                    _windrosePlusError),
                _checkedAt,
                _checking);
        }
    }

    public async Task<UpdateStatus> CheckAsync(CancellationToken cancellationToken)
    {
        await _checkLock.WaitAsync(cancellationToken);
        try
        {
            SetChecking(true);
            var game = ReadGameAsync(cancellationToken);
            var windrosePlus = ReadAsync(_sources.ReadLatestWindrosePlusVersionAsync, cancellationToken);
            await Task.WhenAll(game, windrosePlus);
            lock (_gate)
            {
                // A failed check keeps the last known release next to the error instead of forgetting it.
                _latestGame = game.Result.Value ?? _latestGame;
                _gameError = game.Result.Error;
                _latestWindrosePlus = windrosePlus.Result.Value ?? _latestWindrosePlus;
                _windrosePlusError = windrosePlus.Result.Error;
                _checkedAt = _time.GetUtcNow();
            }
        }
        finally
        {
            SetChecking(false);
            _checkLock.Release();
        }

        var status = GetStatus();
        Announce(status);
        return status;
    }

    internal static bool IsNewerBuild(string? installed, string? latest)
    {
        return ulong.TryParse(installed, out var installedId) && ulong.TryParse(latest, out var latestId) && latestId > installedId;
    }

    internal static bool IsNewerVersion(string? installed, string? latest)
    {
        return Version.TryParse(installed?.TrimStart('v', 'V'), out var installedVersion) &&
            Version.TryParse(latest?.TrimStart('v', 'V'), out var latestVersion) &&
            latestVersion > installedVersion;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, _time, stoppingToken);
            using var timer = new PeriodicTimer(CheckInterval);
            do
            {
                if (IsDue())
                {
                    await CheckAsync(stoppingToken);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private bool IsDue()
    {
        if (!_config.Updates.CheckEnabled || _operations.GetState().ActiveOperation is not null)
        {
            return false;
        }

        lock (_gate)
        {
            return _checkedAt is null ||
                _time.GetUtcNow() - _checkedAt >= TimeSpan.FromHours(Math.Clamp(_config.Updates.IntervalHours, 1, 168));
        }
    }

    // SteamCMD must not run twice at once, and a server operation may be about to run it, so the check gives way.
    private async Task<(string? Value, string? Error)> ReadGameAsync(CancellationToken cancellationToken)
    {
        const string BusyMessage = "A server operation is in progress; the game build was not checked.";
        if (_operations.GetState().ActiveOperation is not null)
        {
            return (null, BusyMessage);
        }

        using var yield = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var read = ReadAsync(_sources.ReadLatestGameBuildAsync, yield.Token);
        while (await Task.WhenAny(read, Task.Delay(OperationPollInterval, cancellationToken)) != read)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_operations.GetState().ActiveOperation is null)
            {
                continue;
            }

            await yield.CancelAsync();
            try
            {
                return await read;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return (null, BusyMessage);
            }
        }

        return await read;
    }

    private async Task<(string? Value, string? Error)> ReadAsync(
        Func<CancellationToken, Task<string>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await read(cancellationToken), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Update check: {Message}", ex.Message);
            return (null, ex.Message);
        }
    }

    // One alert per release, however many checks see it.
    private void Announce(UpdateStatus status)
    {
        if (status.Game.UpdateAvailable && _announcedGame != status.Game.Latest)
        {
            _announcedGame = status.Game.Latest;
            _alerts.Publish(new Alert(
                AlertKind.UpdateAvailable,
                "Windrose server update available",
                $"Build {status.Game.Latest} is out; build {status.Game.Installed} is installed. Players on the new version cannot join until the server is updated.",
                _time.GetUtcNow()));
        }

        if (status.WindrosePlus.UpdateAvailable && _announcedWindrosePlus != status.WindrosePlus.Latest)
        {
            _announcedWindrosePlus = status.WindrosePlus.Latest;
            _alerts.Publish(new Alert(
                AlertKind.UpdateAvailable,
                "WindrosePlus update available",
                $"Version {status.WindrosePlus.Latest} is out; version {status.WindrosePlus.Installed} is installed.",
                _time.GetUtcNow()));
        }
    }

    private string? ReadInstalledWindrosePlus()
    {
        try
        {
            var version = _dataFiles.ReadStatus()?.WindrosePlusVersion;
            return string.IsNullOrWhiteSpace(version) ? null : version.Trim().TrimStart('v', 'V');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private void SetChecking(bool checking)
    {
        lock (_gate)
        {
            _checking = checking;
        }
    }
}
