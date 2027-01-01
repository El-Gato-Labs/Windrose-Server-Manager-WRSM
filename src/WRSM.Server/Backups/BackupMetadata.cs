using System.Globalization;
using System.Text.Json;

namespace WRSM.Server.Backups;

internal sealed record BackupMetadata(
    DateTimeOffset? CreatedAt,
    string? Mode,
    string? Note,
    string? SourceProfile,
    string? ServerId,
    string? ServerName,
    string? InstallDir,
    string? WorldIslandId,
    bool Complete,
    long? SizeBytes,
    bool? HasWorld = null,
    bool? TakenWhileRunning = null)
{
    // Reads backup-info.json written by any WRSM version. Property names are matched case-insensitively.
    // A new-layout backup whose metadata is missing or unreadable cannot be proven complete, so it is reported
    // incomplete; legacy backups without metadata predate completeness tracking and are treated as complete.
    public static BackupMetadata Read(string backupDirectory, bool legacy)
    {
        var path = Path.Combine(backupDirectory, BackupLayout.MetadataFileName);
        if (!File.Exists(path))
        {
            return Unknown(legacy, legacy ? null : "Backup metadata is missing.");
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Unknown(legacy, "Backup metadata could not be read.");
            }

            var createdAt = TryGetString(root, "CreatedAt", out var createdText) &&
                DateTimeOffset.TryParse(createdText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed
                : (DateTimeOffset?)null;
            var complete = TryGetBool(root, "Complete", out var recordedComplete)
                ? recordedComplete
                : !HasLegacyWarnings(root) && !RobocopyFailed(root);
            long? sizeBytes = TryGetProperty(root, "SizeBytes", out var sizeElement) &&
                sizeElement.ValueKind == JsonValueKind.Number &&
                sizeElement.TryGetInt64(out var size)
                ? size
                : null;

            return new BackupMetadata(
                createdAt,
                TryGetString(root, "Mode", out var mode) ? mode : null,
                TryGetString(root, "Note", out var note) ? note : null,
                TryGetString(root, "SourceProfile", out var source) ? source : null,
                TryGetString(root, "ServerId", out var serverId) ? serverId : null,
                TryGetString(root, "ServerName", out var serverName) ? serverName : null,
                ReadInstallDir(root),
                TryGetString(root, "WorldIslandId", out var worldId) ? worldId : null,
                complete,
                sizeBytes,
                TryGetBool(root, "HasWorld", out var hasWorld) ? hasWorld : null,
                TryGetBool(root, "TakenWhileRunning", out var takenWhileRunning) ? takenWhileRunning : null);
        }
        catch (JsonException)
        {
            return Unknown(legacy, "Backup metadata could not be read.");
        }
        catch (IOException)
        {
            return Unknown(legacy, "Backup metadata could not be read.");
        }
    }

    private static BackupMetadata Unknown(bool legacy, string? note)
    {
        return new BackupMetadata(null, null, note, null, null, null, null, null, legacy, null);
    }

    // The install a backup was taken from. Older backups only recorded GameDirectory, or the SaveProfiles folder they
    // copied (<install>/R5/Saved/SaveProfiles, or one profile in it), so the install is derived from those when InstallDir is absent.
    private static string? ReadInstallDir(JsonElement root)
    {
        if (TryGetString(root, "InstallDir", out var installDir) && !string.IsNullOrWhiteSpace(installDir))
        {
            return installDir;
        }

        if (TryGetString(root, "GameDirectory", out var gameDirectory) && !string.IsNullOrWhiteSpace(gameDirectory))
        {
            return gameDirectory;
        }

        if (TryGetString(root, "SourceProfile", out var sourceProfile) && !string.IsNullOrWhiteSpace(sourceProfile))
        {
            var trimmed = Path.TrimEndingDirectorySeparator(sourceProfile);
            if (BackupContents.ReadProfileName(sourceProfile) is not null)
            {
                trimmed = Path.GetDirectoryName(trimmed) ?? "";
            }

            for (var level = 0; level < BackupLayout.SaveProfilesPath.Length; level++)
            {
                trimmed = Path.GetDirectoryName(trimmed) ?? "";
            }

            return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
        }

        return null;
    }

    // Backups written before completeness tracking recorded skipped files under "Warnings".
    private static bool HasLegacyWarnings(JsonElement root)
    {
        return TryGetProperty(root, "Warnings", out var warnings) &&
            warnings.ValueKind == JsonValueKind.Array &&
            warnings.GetArrayLength() > 0;
    }

    // A script that copies with robocopy records its exit code: 8 and above mean some files were not copied.
    private static bool RobocopyFailed(JsonElement root)
    {
        return TryGetProperty(root, "RobocopyExitCode", out var exitCode) &&
            exitCode.ValueKind == JsonValueKind.Number &&
            (!exitCode.TryGetInt32(out var code) || code is < 0 or >= 8);
    }

    private static bool TryGetProperty(JsonElement root, string name, out JsonElement value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetString(JsonElement root, string name, out string? value)
    {
        if (TryGetProperty(root, name, out var element) && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString();
            return true;
        }

        value = null;
        return false;
    }

    private static bool TryGetBool(JsonElement root, string name, out bool value)
    {
        if (TryGetProperty(root, name, out var element) &&
            element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = element.GetBoolean();
            return true;
        }

        value = false;
        return false;
    }
}
