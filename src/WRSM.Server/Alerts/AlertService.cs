using System.Threading.Channels;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Alerts;

// Collects alerts from the audit log and from its own periodic checks, and sends them one at a time in the background so
// a slow webhook never holds up a server operation.
public sealed class AlertService : BackgroundService
{
    public const int QueueCapacity = 100;
    private const long BytesPerGigabyte = 1024L * 1024 * 1024;

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DiskCheckInterval = TimeSpan.FromMinutes(5);

    private readonly WrsmConfig _config;
    private readonly AuditLog _audit;
    private readonly IAlertSender _sender;
    private readonly ServerOperationStore _operations;
    private readonly PlayerHistoryService _history;
    private readonly ILogger<AlertService> _logger;
    private readonly TimeProvider _time;
    private readonly Func<string, long?> _readFreeBytes;
    private readonly HashSet<string> _lowDrives = new(StringComparer.OrdinalIgnoreCase);

    // A flood (a crash loop, a dead webhook) drops the oldest alerts instead of growing without bound.
    private readonly Channel<Alert> _queue = Channel.CreateBounded<Alert>(
        new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest });

    private ManagedProcessState? _previousGameState;
    private DateTimeOffset _nextDiskCheck = DateTimeOffset.MinValue;
    private DateTimeOffset? _playersSeenUntil;
    private string? _playersGameDirectory;

    public AlertService(
        WrsmConfig config,
        AuditLog audit,
        IAlertSender sender,
        ServerOperationStore operations,
        PlayerHistoryService history,
        ILogger<AlertService> logger,
        TimeProvider? timeProvider = null,
        Func<string, long?>? readFreeBytes = null)
    {
        _config = config;
        _audit = audit;
        _sender = sender;
        _operations = operations;
        _history = history;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _readFreeBytes = readFreeBytes ?? ReadFreeBytes;
    }

    public void Publish(Alert alert)
    {
        if (AlertRules.IsWanted(alert.Kind, _config.Alerts))
        {
            _queue.Writer.TryWrite(alert);
        }
    }

    // Sends right away and reports the outcome, for the "send test alert" button. Works while alerts are turned off.
    public Task<AlertSendResult> SendTestAsync(CancellationToken cancellationToken)
    {
        return _sender.SendAsync(
            new Alert(AlertKind.Test, "Test alert", "WRSM alerts are working.", _time.GetUtcNow()),
            cancellationToken);
    }

    internal bool TryTakeQueued(out Alert? alert)
    {
        return _queue.Reader.TryRead(out alert);
    }

    internal void CheckOnce()
    {
        CheckGame();
        CheckPlayers();
        var now = _time.GetUtcNow();
        if (now >= _nextDiskCheck)
        {
            _nextDiskCheck = now + DiskCheckInterval;
            CheckDisks();
        }
    }

    internal void OnAudited(AuditEntry entry)
    {
        if (AlertRules.FromAudit(entry, _config) is { } alert)
        {
            Publish(alert);
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Subscribed before any hosted service registered later can audit something.
        _audit.Appended += OnAudited;
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _audit.Appended -= OnAudited;
        await base.StopAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return Task.WhenAll(SendLoopAsync(stoppingToken), CheckLoopAsync(stoppingToken));
    }

    private async Task SendLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var alert in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    var result = await _sender.SendAsync(alert, stoppingToken);
                    if (!result.Success)
                    {
                        _logger.LogWarning("Alert \"{Title}\" was not delivered: {Message}", alert.Title, result.Message);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Alert \"{Title}\" was not delivered.", alert.Title);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task CheckLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    CheckOnce();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Alert check failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // With Auto Restart on, the watchdog audits every crash. With it off nobody else would notice one.
    private void CheckGame()
    {
        var state = _operations.GetState();
        var current = state.Game.State;
        if (current == ManagedProcessState.Unknown || state.ActiveOperation is not null)
        {
            return;
        }

        var previous = _previousGameState;
        _previousGameState = current;
        if (previous == ManagedProcessState.Running &&
            current == ManagedProcessState.Stopped &&
            !state.MaintenanceMode &&
            state.WatchdogMode != WatchdogMode.Enabled)
        {
            Publish(new Alert(
                AlertKind.ServerDown,
                "Server stopped unexpectedly",
                "Auto Restart is off or suspended, so it was not started again.",
                _time.GetUtcNow()));
        }
    }

    private void CheckPlayers()
    {
        if (!AlertRules.IsWanted(AlertKind.PlayerActivity, _config.Alerts))
        {
            _playersSeenUntil = null;
            return;
        }

        // The first look, and the first after a server switch, only sets the starting point: history is not news.
        var gameDirectory = _config.Operations.GameDirectory;
        var now = _time.GetUtcNow();
        if (_playersSeenUntil is not { } since || !string.Equals(_playersGameDirectory, gameDirectory, StringComparison.OrdinalIgnoreCase))
        {
            _playersSeenUntil = now;
            _playersGameDirectory = gameDirectory;
            return;
        }

        foreach (var activity in _history.ReadActivityAfter(since))
        {
            _playersSeenUntil = activity.Timestamp;
            Publish(new Alert(
                AlertKind.PlayerActivity,
                activity.Joined ? "Player joined" : "Player left",
                activity.Name,
                activity.Timestamp));
        }
    }

    private void CheckDisks()
    {
        var threshold = _config.Alerts.LowDiskGigabytes * BytesPerGigabyte;
        var drives = new[] { _config.Operations.GameDirectory, _config.Backups.GetEffectiveDirectory() }
            .Where(static path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetPathRoot)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var drive in drives)
        {
            if (_readFreeBytes(drive) is not { } free)
            {
                continue;
            }

            if (free >= threshold)
            {
                _lowDrives.Remove(drive);
            }
            else if (_lowDrives.Add(drive))
            {
                Publish(new Alert(
                    AlertKind.LowDisk,
                    "Low disk space",
                    FormattableString.Invariant($"Drive {drive.TrimEnd('\\')} has {free / (double)BytesPerGigabyte:0.0} GB free."),
                    _time.GetUtcNow()));
            }
        }
    }

    private static long? ReadFreeBytes(string root)
    {
        try
        {
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
