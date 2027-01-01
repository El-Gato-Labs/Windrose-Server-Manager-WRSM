using System.Text.Json.Serialization;

namespace WRSM.Server.Config;

public sealed class WrsmConfig
{
    public WrsmServerConfig Server { get; set; } = new();
    public WrsmAuthConfig Auth { get; set; } = new();
    public WindrosePlusConfig WindrosePlus { get; set; } = new();
    public WindroseCompanionConfig WindroseCompanion { get; set; } = new();
    public WrsmLiveMapRelayConfig LiveMapRelay { get; set; } = new();
    public WrsmOperationsConfig Operations { get; set; } = new();
    public WrsmBackupsConfig Backups { get; set; } = new();
    public WrsmAlertsConfig Alerts { get; set; } = new();
    public WrsmUpdatesConfig Updates { get; set; } = new();
    public List<WrsmManagedServerConfig> Servers { get; set; } = [];
    public string ActiveServerId { get; set; } = "";
    public bool AutoStartServerOnAppLaunch { get; set; }
}

public sealed class WrsmServerConfig
{
    public int Port { get; set; } = 8791;
    public string BindAddress { get; set; } = "127.0.0.1";
}

public sealed class WrsmAuthConfig
{
    public bool Enabled { get; set; }
    public string PasswordHash { get; set; } = "";
    public string? FirstRunPassword { get; set; }
}

public sealed class WindrosePlusConfig
{
    public string BaseUrl { get; set; } = "http://localhost:8780";
    public string RconPassword { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 6;
}

public sealed class WindroseCompanionConfig
{
    public bool Enabled { get; set; } = true;
    public string WebSocketUrl { get; set; } = "ws://127.0.0.1:47437";
    public int TimeoutMilliseconds { get; set; } = 350;
}

public sealed class WrsmLiveMapRelayConfig
{
    public bool Enabled { get; set; } = true;
    public int IntervalMilliseconds { get; set; } = 1000;
    public int MaxAgeSeconds { get; set; } = 5;
    public bool RegisterHostedService { get; set; } = true;
}

public sealed class WrsmOperationsConfig
{
    public string GameDirectory { get; set; } = "";
    public string GameLauncher { get; set; } = "";
    public string WindrosePlusLauncher { get; set; } = "";
    public string SteamCmdPath { get; set; } = "";
    public string SteamAppId { get; set; } = "4129620";
    public string[] GameProcessNames { get; set; } = ["WindroseServer", "WindroseServer-Win64-Shipping"];
    public string[] WindrosePlusProcessNames { get; set; } = [];
    public int StopTimeoutSeconds { get; set; } = 90;
    public WrsmWatchdogConfig Watchdog { get; set; } = new();
    public WrsmScheduledRestartConfig ScheduledRestart { get; set; } = new();
}

public sealed class WrsmWatchdogConfig
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 15;
    public int MaxRestarts { get; set; } = 3;
    public int RestartWindowMinutes { get; set; } = 10;
    public bool RegisterHostedService { get; set; } = true;
}

[JsonConverter(typeof(JsonStringEnumConverter<ScheduledRestartPlayerPolicy>))]
public enum ScheduledRestartPlayerPolicy
{
    Postpone,
    WarnThenRestart,
    Force
}

public sealed class WrsmScheduledRestartConfig
{
    public bool Enabled { get; set; }
    public string TimeOfDay { get; set; } = "04:30";
    public string TimeZoneId { get; set; } = "";
    public bool UpdateFirst { get; set; } = true;
    public ScheduledRestartPlayerPolicy WhenPlayersOnline { get; set; } = ScheduledRestartPlayerPolicy.Postpone;
    public int MaxPostponeMinutes { get; set; } = 60;
    public int[] WarningMinutes { get; set; } = [10, 5, 1];
    public string Actor { get; set; } = "scheduler";
    public bool RegisterHostedService { get; set; } = true;
}

public sealed class WrsmBackupsConfig
{
    public string Directory { get; set; } = "";
    public string ScriptPath { get; set; } = "";
    public string DailyTaskName { get; set; } = "Windrose Backup Daily";
    public string HourlyTaskName { get; set; } = "Windrose Backup Hourly";
    public bool RegisterHostedService { get; set; } = true;
    public bool HourlyEnabled { get; set; } = true;
    public bool DailyEnabled { get; set; } = true;
    public int HourlyMinute { get; set; } = 0;
    public string DailyTimeOfDay { get; set; } = "04:10";
    public string TimeZoneId { get; set; } = "";
    public int HourlyKeep { get; set; } = 24;
    public int DailyKeep { get; set; } = 14;
    public int SafetyKeep { get; set; } = 10;
    public string Actor { get; set; } = "scheduler";

    public string GetEffectiveDirectory()
    {
        if (!string.IsNullOrWhiteSpace(Directory))
        {
            return Directory;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WRSM",
            "backups");
    }
}

// Outbound alerts to one Discord, Slack or plain JSON webhook. The URL is a secret: it is never returned by the API.
public sealed class WrsmAlertsConfig
{
    public bool Enabled { get; set; }
    public string WebhookUrl { get; set; } = "";
    public bool ServerDown { get; set; } = true;
    public bool OperationFailed { get; set; } = true;
    public bool BackupFailed { get; set; } = true;
    public bool LowDisk { get; set; } = true;
    public bool UpdateAvailable { get; set; } = true;
    public bool PlayerActivity { get; set; }
    public int LowDiskGigabytes { get; set; } = 10;
    public bool RegisterHostedService { get; set; } = true;
}

public sealed class WrsmUpdatesConfig
{
    public bool CheckEnabled { get; set; } = true;
    public int IntervalHours { get; set; } = 6;
    public bool RegisterHostedService { get; set; } = true;
}

public sealed class WrsmManagedServerConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string InstallDir { get; set; } = "";
    public string GameLauncher { get; set; } = "";
    public string WindrosePlusLauncher { get; set; } = "";
    public string WindrosePlusBaseUrl { get; set; } = "";
    public string RconPassword { get; set; } = "";
    public bool AutoStartOnAppLaunch { get; set; }
}
