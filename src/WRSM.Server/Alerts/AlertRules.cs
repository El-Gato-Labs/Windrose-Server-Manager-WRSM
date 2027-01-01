using WRSM.Server.Api;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Operations;

namespace WRSM.Server.Alerts;

public enum AlertKind
{
    Test,
    ServerDown,
    OperationFailed,
    BackupFailed,
    LowDisk,
    UpdateAvailable,
    PlayerActivity
}

public sealed record Alert(AlertKind Kind, string Title, string Message, DateTimeOffset Timestamp);

// Decides which audited events are worth an alert. An admin sees the result of their own click, so only what WRSM did by
// itself (schedules, Auto Restart, auto-start) is reported.
public static class AlertRules
{
    public static Alert? FromAudit(AuditEntry entry, WrsmConfig config)
    {
        // An automatic action that found another one running did nothing and tries again.
        if (!entry.Success && entry.Message == ServerOperationsService.BusyMessage)
        {
            return null;
        }

        var message = LogResponseSanitizer.SanitizeText(entry.Message);
        switch (entry.Action)
        {
            case "server.Start" when entry.Admin == "watchdog":
                return entry.Success
                    ? new Alert(AlertKind.ServerDown, "Server crashed and was restarted", "Auto Restart started it again.", entry.Timestamp)
                    : new Alert(AlertKind.ServerDown, "Server crashed and could not be restarted", message, entry.Timestamp);
            case "watchdog.suspended":
                return new Alert(AlertKind.ServerDown, "Auto Restart suspended", message, entry.Timestamp);
            case "watchdog.notResponding":
                return new Alert(AlertKind.ServerDown, "Server is not responding", message, entry.Timestamp);
            case "backups.scheduled.run" when !entry.Success:
                return new Alert(AlertKind.BackupFailed, $"{entry.Target} backup failed", message, entry.Timestamp);
            case "server.scheduledRestart.skipped":
                return new Alert(AlertKind.OperationFailed, "Scheduled restart skipped", message, entry.Timestamp);
        }

        return !entry.Success && entry.Action.StartsWith("server.", StringComparison.Ordinal) && IsAutomated(entry.Admin, config)
            ? new Alert(AlertKind.OperationFailed, $"{entry.Action["server.".Length..]} failed", message, entry.Timestamp)
            : null;
    }

    public static bool IsWanted(AlertKind kind, WrsmAlertsConfig config)
    {
        return config.Enabled && !string.IsNullOrWhiteSpace(config.WebhookUrl) && kind switch
        {
            AlertKind.ServerDown => config.ServerDown,
            AlertKind.OperationFailed => config.OperationFailed,
            AlertKind.BackupFailed => config.BackupFailed,
            AlertKind.LowDisk => config.LowDisk,
            AlertKind.UpdateAvailable => config.UpdateAvailable,
            AlertKind.PlayerActivity => config.PlayerActivity,
            _ => true
        };
    }

    private static bool IsAutomated(string actor, WrsmConfig config)
    {
        return actor is "watchdog" or "autostart" or "scheduler" ||
            string.Equals(actor, config.Operations.ScheduledRestart.Actor, StringComparison.Ordinal);
    }
}
