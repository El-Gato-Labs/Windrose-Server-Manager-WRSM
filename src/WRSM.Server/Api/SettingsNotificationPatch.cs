using System.Text.Json;
using WRSM.Server.Alerts;
using WRSM.Server.Config;

namespace WRSM.Server.Api;

// The alerts and updates sections of PUT /api/v1/settings. Each replaces nothing unless every field in it is valid.
internal static class SettingsNotificationPatch
{
    public static bool TryApplyAlerts(JsonElement patch, WrsmAlertsConfig config, out string target, out string error)
    {
        return TryApply(patch, "alerts", ApplyField, out target, out error) && RequireWebhook(out error);

        string? ApplyField(JsonProperty property)
        {
            switch (property.Name)
            {
                case "webhookUrl":
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        return "alerts.webhookUrl must be a string.";
                    }

                    if (!WebhookAlertSender.TryValidateUrl(property.Value.GetString(), out var url, out var urlError))
                    {
                        return urlError;
                    }

                    config.WebhookUrl = url;
                    return null;
                case "lowDiskGigabytes":
                    return ReadInt(property, "alerts", 1, 1000, value => config.LowDiskGigabytes = value);
                case "enabled":
                    return ReadBool(property, "alerts", value => config.Enabled = value);
                case "serverDown":
                    return ReadBool(property, "alerts", value => config.ServerDown = value);
                case "operationFailed":
                    return ReadBool(property, "alerts", value => config.OperationFailed = value);
                case "backupFailed":
                    return ReadBool(property, "alerts", value => config.BackupFailed = value);
                case "lowDisk":
                    return ReadBool(property, "alerts", value => config.LowDisk = value);
                case "updateAvailable":
                    return ReadBool(property, "alerts", value => config.UpdateAvailable = value);
                case "playerActivity":
                    return ReadBool(property, "alerts", value => config.PlayerActivity = value);
                default:
                    return $"Unsupported alerts setting: {property.Name}.";
            }
        }

        bool RequireWebhook(out string message)
        {
            message = config.Enabled && string.IsNullOrWhiteSpace(config.WebhookUrl)
                ? "Enter a webhook URL before turning alerts on."
                : "";
            return message.Length == 0;
        }
    }

    public static bool TryApplyUpdates(JsonElement patch, WrsmUpdatesConfig config, out string target, out string error)
    {
        return TryApply(
            patch,
            "updates",
            property => property.Name switch
            {
                "checkEnabled" => ReadBool(property, "updates", value => config.CheckEnabled = value),
                "intervalHours" => ReadInt(property, "updates", 1, 168, value => config.IntervalHours = value),
                _ => $"Unsupported updates setting: {property.Name}."
            },
            out target,
            out error);
    }

    private static bool TryApply(
        JsonElement patch,
        string section,
        Func<JsonProperty, string?> applyField,
        out string target,
        out string error)
    {
        target = "";
        error = "";
        if (patch.ValueKind != JsonValueKind.Object)
        {
            error = $"{section} settings must be an object.";
            return false;
        }

        var changed = new List<string>();
        foreach (var property in patch.EnumerateObject())
        {
            if (applyField(property) is { } failure)
            {
                error = failure;
                return false;
            }

            changed.Add($"{section}.{property.Name}");
        }

        target = string.Join(",", changed);
        return true;
    }

    private static string? ReadBool(JsonProperty property, string section, Action<bool> apply)
    {
        if (property.Value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            return $"{section}.{property.Name} must be a boolean.";
        }

        apply(property.Value.GetBoolean());
        return null;
    }

    private static string? ReadInt(JsonProperty property, string section, int min, int max, Action<int> apply)
    {
        if (property.Value.ValueKind != JsonValueKind.Number ||
            !property.Value.TryGetInt32(out var value) ||
            value < min ||
            value > max)
        {
            return $"{section}.{property.Name} must be between {min} and {max}.";
        }

        apply(value);
        return null;
    }
}
