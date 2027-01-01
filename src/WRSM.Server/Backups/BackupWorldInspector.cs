using System.Text.Json;
using WRSM.Server.WindrosePlus;

namespace WRSM.Server.Backups;

// Windrose stores a world at SaveProfiles/<profile>/RocksDB_v2/<version>/Worlds/<WorldIslandId>/ (older installs use a
// RocksDB folder) and ServerDescription.json names the world to load. If the named world folder is missing the server
// silently generates a brand new world, so a backup is only restorable when both agree.
internal static class BackupWorldInspector
{
    public static string? ReadWorldIslandId(string serverDescriptionPath)
    {
        if (!File.Exists(serverDescriptionPath))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(serverDescriptionPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !TryGetProperty(document.RootElement, "ServerDescription_Persistent", out var persistent) ||
                persistent.ValueKind != JsonValueKind.Object ||
                !TryGetProperty(persistent, "WorldIslandId", out var worldId) ||
                worldId.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var value = worldId.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    // True when the backup's SaveProfiles holds the named world as live data, judged by the same rules the server and the
    // map use to pick the active world: Worlds/<id> matched case-insensitively with real world data in it, never a copy
    // under a *_Backups folder (RocksDB_v2_Backups is the game's own copy), whichever engine folder it sits in.
    // I/O problems surface as IOException or UnauthorizedAccessException so an unreadable backup is not mistaken for a missing world.
    public static bool WorldFolderExists(string saveProfilesDirectory, string worldIslandId)
    {
        if (string.IsNullOrWhiteSpace(worldIslandId))
        {
            return false;
        }

        return FindWorld(saveProfilesDirectory, worldIslandId).Path is not null;
    }

    // True when the SaveProfiles folder holds a restorable world. A null id accepts the only world there is, which is how a
    // backup taken without a readable ServerDescription.json is judged.
    public static bool SaveProfilesHaveWorld(string saveProfilesDirectory, string? worldIslandId)
    {
        return Directory.Exists(saveProfilesDirectory) && FindWorld(saveProfilesDirectory, worldIslandId).Path is not null;
    }

    // Locates the world with the server's own selection rules, then requires that its folder holds a database the game can
    // open. A folder with only CURRENT is what a copy of a database that was being rewritten leaves behind.
    public static WorldDirectoryLookup FindWorld(string saveProfilesDirectory, string? worldIslandId)
    {
        var lookup = WindroseWorldLocator.LocateWorldDirectoryInSaveProfiles(saveProfilesDirectory, worldIslandId);
        if (lookup.Path is null || HasRestorableData(lookup.Path))
        {
            return lookup;
        }

        return WorldDirectoryLookup.NotFound(
            $"The world folder {Path.GetFileName(lookup.Path)} holds only part of its database (no MANIFEST, tables or WorldDescription.json).");
    }

    // A restorable database has WorldDescription.json, at least one table, or the CURRENT and MANIFEST files RocksDB needs to open it.
    public static bool HasRestorableData(string worldDirectory)
    {
        var names = Directory
            .EnumerateFiles(worldDirectory, "*", SearchOption.TopDirectoryOnly)
            .Select(static file => Path.GetFileName(file))
            .ToList();
        return names.Any(static name =>
                string.Equals(name, WindroseWorldLocator.WorldDescriptionFileName, StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".sst", StringComparison.OrdinalIgnoreCase)) ||
            BackupLayout.IsRocksDbFileSet(names);
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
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
}
