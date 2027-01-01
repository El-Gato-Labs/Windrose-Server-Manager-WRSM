using System.Text.Json;
using System.Text.RegularExpressions;

namespace WRSM.Server.WindrosePlus;

// Finds the live WorldDescription.json (or the world folder that holds it) of a Windrose dedicated server.
// Save data lives under R5/Saved/SaveProfiles/<profile>/RocksDB[_vN]/<version>/Worlds/<WorldIslandId>/WorldDescription.json.
// The game also keeps copies under *_Backups folders, and older installs may still carry a legacy "RocksDB" folder next
// to "RocksDB_v2"; those copies are stale and must never be picked as the live file. Both lookups walk the same
// Worlds/<id> folders and apply the same selection, so a file lookup never lands in a different world than the folder lookup.
public static partial class WindroseWorldLocator
{
    public const string WorldDescriptionFileName = "WorldDescription.json";

    private const string BackupFolderSuffix = "_Backups";
    private const string WorldsFolderName = "Worlds";
    private const string DatabaseCurrentFileName = "CURRENT";

    // The world file of the server, or null when it cannot be resolved unambiguously (see Locate for the reason).
    public static string? FindWorldDescriptionPath(string gameDirectory, string? worldIslandId)
    {
        return Locate(gameDirectory, worldIslandId).Path;
    }

    // Same as FindWorldDescriptionPath, but explains why no file was resolved.
    public static WorldDescriptionLookup Locate(string gameDirectory, string? worldIslandId)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return WorldDescriptionLookup.NotFound("No game directory is configured for the selected server.");
        }

        var saveProfiles = Path.Combine(gameDirectory, "R5", "Saved", "SaveProfiles");
        if (!Directory.Exists(saveProfiles))
        {
            return WorldDescriptionLookup.NotFound(
                "No world save data was found (R5\\Saved\\SaveProfiles does not exist). Start the server once so the game creates its world.");
        }

        List<WorldCandidate> candidates;
        try
        {
            candidates = EnumerateLiveWorldDirectories(saveProfiles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return WorldDescriptionLookup.NotFound($"The world save data could not be read: {ex.Message}");
        }

        if (candidates.Count == 0)
        {
            return WorldDescriptionLookup.NotFound(
                "No WorldDescription.json was found under R5\\Saved\\SaveProfiles. Start the server once so the game creates its world.");
        }

        // The world is chosen exactly as LocateWorldDirectory chooses it; only then is its description looked for. A world
        // folder that has none is reported instead of silently falling back to another folder's file.
        var (match, error) = SelectWorld(candidates, worldIslandId);
        if (match is null)
        {
            return WorldDescriptionLookup.NotFound(error ?? "The active world could not be determined.");
        }

        var description = Path.Combine(match.Path, WorldDescriptionFileName);
        return File.Exists(description)
            ? WorldDescriptionLookup.Found(description)
            : WorldDescriptionLookup.NotFound(
                $"The world folder {match.Relative} has no {WorldDescriptionFileName}. Start the server once so the game creates it.");
    }

    // The world folder (Worlds/<WorldIslandId>, the directory that holds the world's database files and its
    // WorldDescription.json) of the server, for callers that read the world's save data instead of WorldDescription.json.
    // Same selection rules as Locate; the reason is in the result when no folder was resolved.
    // A folder only counts as a world when it sits directly under a "Worlds" folder and holds world data (a
    // WorldDescription.json, a .sst file or the database's CURRENT file), so empty placeholder folders never shadow real data.
    // Unlike Locate this does not swallow I/O problems: an unreadable SaveProfiles tree throws IOException or
    // UnauthorizedAccessException so the caller can tell "no such world" from "could not look".
    public static WorldDirectoryLookup LocateWorldDirectory(string gameDirectory, string? worldIslandId)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return WorldDirectoryLookup.NotFound("No game directory is configured for the selected server.");
        }

        return LocateWorldDirectoryInSaveProfiles(
            Path.Combine(gameDirectory, "R5", "Saved", "SaveProfiles"),
            worldIslandId);
    }

    // LocateWorldDirectory for a SaveProfiles folder that is not inside a game directory, such as the copy kept in a backup.
    public static WorldDirectoryLookup LocateWorldDirectoryInSaveProfiles(string saveProfiles, string? worldIslandId)
    {
        if (string.IsNullOrWhiteSpace(saveProfiles) || !Directory.Exists(saveProfiles))
        {
            return WorldDirectoryLookup.NotFound(
                "No world save data was found (R5\\Saved\\SaveProfiles does not exist). Start the server once so the game creates its world.");
        }

        var candidates = EnumerateLiveWorldDirectories(saveProfiles);
        if (candidates.Count == 0)
        {
            return WorldDirectoryLookup.NotFound(
                "No world folder was found under R5\\Saved\\SaveProfiles. Start the server once so the game creates its world.");
        }

        var (match, error) = SelectWorld(candidates, worldIslandId);
        return match is null
            ? WorldDirectoryLookup.NotFound(error ?? "The active world could not be determined.")
            : WorldDirectoryLookup.Found(match.Path);
    }

    // ServerDescription_Persistent.WorldIslandId from R5/ServerDescription.json; empty when missing or unreadable.
    public static string ReadWorldIslandId(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return "";
        }

        var path = Path.Combine(gameDirectory, "R5", "ServerDescription.json");
        if (!File.Exists(path))
        {
            return "";
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("ServerDescription_Persistent", out var persistent) &&
                persistent.ValueKind == JsonValueKind.Object &&
                persistent.TryGetProperty("WorldIslandId", out var worldIslandId) &&
                worldIslandId.ValueKind == JsonValueKind.String
                    ? worldIslandId.GetString()?.Trim() ?? ""
                    : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "";
        }
    }

    // The one selection rule set shared by every lookup: with an id, the best-ranked folder of that name; without one, only an
    // unambiguous single world. Ranking is the engine folder (higher RocksDB_vN first, bare RocksDB last), then the database
    // version folder (highest System.Version first, unparsable names last). Neither file times nor folder names decide: when
    // folders still tie, whether in different save profiles or inside one, the active world cannot be told apart and the
    // lookup says so instead of guessing.
    private static (WorldCandidate? Match, string? Error) SelectWorld(
        IReadOnlyList<WorldCandidate> candidates,
        string? worldIslandId)
    {
        var id = worldIslandId?.Trim() ?? "";
        if (id.Length == 0)
        {
            return candidates.Count == 1
                ? (candidates[0], null)
                : (null, "Multiple worlds were found and ServerDescription.json has no WorldIslandId, so the active world cannot be determined.");
        }

        var ranked = candidates
            .Where(candidate => string.Equals(candidate.WorldFolder, id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static candidate => candidate, WorldRankComparer.Instance)
            .ThenBy(static candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ranked.Count == 0)
        {
            return (null, $"No world matches WorldIslandId {id}.");
        }

        var tied = ranked
            .TakeWhile(candidate => WorldRankComparer.Instance.Compare(candidate, ranked[0]) == 0)
            .ToList();
        var profiles = tied
            .Select(static candidate => candidate.Profile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (profiles.Count > 1)
        {
            return (null,
                $"WorldIslandId {id} exists in several save profiles ({string.Join(", ", profiles)}) with the same database version, " +
                "so the active world cannot be determined. Remove the profile the server does not use.");
        }

        if (tied.Count > 1)
        {
            return (null,
                $"WorldIslandId {id} exists in several folders of one save profile ({string.Join(", ", tied.Select(static candidate => candidate.Relative))}) " +
                "with the same database version, so the active world cannot be determined. Remove the copy the server does not use.");
        }

        return (tied[0], null);
    }

    private static WorldCandidate CreateCandidate(string path, string worldFolder, string[] parentSegments)
    {
        // The engine folder (RocksDB_vN) names the database generation; the folder right below it is the database version
        // and everything above it is the save profile.
        var engineIndex = -1;
        var engineVersion = -1;
        for (var index = 0; index < parentSegments.Length; index++)
        {
            var version = GetEngineVersion(parentSegments[index]);
            if (version > engineVersion)
            {
                engineVersion = version;
                engineIndex = index;
            }
        }

        var relative = string.Join('/', parentSegments.Append(worldFolder));
        if (engineIndex < 0)
        {
            return new WorldCandidate(path, relative, worldFolder, parentSegments.Length == 0 ? "" : parentSegments[0], -1, null);
        }

        Version? databaseVersion = engineIndex + 1 < parentSegments.Length &&
            Version.TryParse(parentSegments[engineIndex + 1], out var parsed)
            ? parsed
            : null;
        return new WorldCandidate(
            path,
            relative,
            worldFolder,
            string.Join('/', parentSegments.Take(engineIndex)),
            engineVersion,
            databaseVersion);
    }

    // Walks SaveProfiles for Worlds/<id> folders without ever entering a *_Backups folder (the game's own copies) or a world
    // folder itself (a database, never a container of further worlds).
    private static List<WorldCandidate> EnumerateLiveWorldDirectories(string saveProfiles)
    {
        var options = new EnumerationOptions { AttributesToSkip = 0 };
        var candidates = new List<WorldCandidate>();
        var pending = new Stack<string>();
        pending.Push(saveProfiles);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            var isWorldsFolder = string.Equals(Path.GetFileName(current), WorldsFolderName, StringComparison.OrdinalIgnoreCase);
            foreach (var child in Directory.EnumerateDirectories(current, "*", options))
            {
                var name = Path.GetFileName(child);
                if (name.EndsWith(BackupFolderSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!isWorldsFolder)
                {
                    pending.Push(child);
                    continue;
                }

                if (HasWorldData(child))
                {
                    var parents = Path.GetRelativePath(saveProfiles, current)
                        .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                    candidates.Add(CreateCandidate(child, name, parents));
                }
            }
        }

        return candidates;
    }

    // Every RocksDB database has a CURRENT file, so a world whose tables have not been flushed (or were skipped in an
    // incomplete backup) still counts; a folder with none of these is an empty placeholder.
    private static bool HasWorldData(string worldDirectory)
    {
        return File.Exists(Path.Combine(worldDirectory, WorldDescriptionFileName)) ||
               File.Exists(Path.Combine(worldDirectory, DatabaseCurrentFileName)) ||
               Directory.EnumerateFiles(worldDirectory, "*.sst", SearchOption.TopDirectoryOnly).Any();
    }

    // RocksDB_v2 is the current save engine folder; a bare "RocksDB" is the legacy layout.
    // A higher version always outranks a lower one so a future RocksDB_v3 never loses to a stale RocksDB_v2.
    private static int GetEngineVersion(string segment)
    {
        if (string.Equals(segment, "RocksDB", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var match = RocksDbVersionPattern().Match(segment);
        return match.Success && int.TryParse(match.Groups["version"].Value, out var version) ? version : -1;
    }

    [GeneratedRegex(@"^RocksDB_v(?<version>\d{1,4})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RocksDbVersionPattern();

    // Relative is the world folder's path below SaveProfiles, for messages. Profile is the save profile folder(s) above the
    // engine folder; DatabaseVersion is the folder below the engine folder when its name parses as a System.Version.
    private sealed record WorldCandidate(
        string Path,
        string Relative,
        string WorldFolder,
        string Profile,
        int EngineVersion,
        Version? DatabaseVersion);

    // Best candidate first: higher engine version, then higher database version, unparsable versions last.
    private sealed class WorldRankComparer : IComparer<WorldCandidate>
    {
        public static WorldRankComparer Instance { get; } = new();

        public int Compare(WorldCandidate? left, WorldCandidate? right)
        {
            if (ReferenceEquals(left, right))
            {
                return 0;
            }

            if (left is null || right is null)
            {
                return left is null ? 1 : -1;
            }

            var engine = right.EngineVersion.CompareTo(left.EngineVersion);
            if (engine != 0)
            {
                return engine;
            }

            if (left.DatabaseVersion is null || right.DatabaseVersion is null)
            {
                return (left.DatabaseVersion is null).CompareTo(right.DatabaseVersion is null);
            }

            return right.DatabaseVersion.CompareTo(left.DatabaseVersion);
        }
    }
}

public sealed record WorldDescriptionLookup(string? Path, string? Error)
{
    public static WorldDescriptionLookup Found(string path) => new(path, null);

    public static WorldDescriptionLookup NotFound(string error) => new(null, error);
}

public sealed record WorldDirectoryLookup(string? Path, string? Error)
{
    public static WorldDirectoryLookup Found(string path) => new(path, null);

    public static WorldDirectoryLookup NotFound(string error) => new(null, error);
}
