using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

public interface IWindroseStaticMapMarkerImporter
{
    IReadOnlyList<WindroseMapPoint> ReadOrImport();
}

public sealed class WindroseStaticMapMarkerImporter : IWindroseStaticMapMarkerImporter
{
    private static readonly byte[] WorldLocationToken = Encoding.ASCII.GetBytes("WorldLocation");
    private const string StaticMarkerClassifierVersion = "static-marker-classifier-v10";
    private const int ScenarioTagFocusedWindowChars = 900;
    private const int ForwardRecordWindowChars = 3600;
    private static readonly Regex ScenarioTagRegex = new(
        @"Scenario\.(?:Chest|TreasureMap)\.[A-Za-z0-9_.]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan MemoryCacheProbeInterval = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly WrsmConfig _config;
    private StaticMapMarkerCache? _memoryCache;
    private DateTimeOffset _lastProbe = DateTimeOffset.MinValue;

    public WindroseStaticMapMarkerImporter(WrsmConfig config)
    {
        _config = config;
    }

    public IReadOnlyList<WindroseMapPoint> ReadOrImport()
    {
        var gameDirectory = _config.Operations.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return Array.Empty<WindroseMapPoint>();
        }

        lock (_gate)
        {
            return ReadOrImportLocked(gameDirectory);
        }
    }

    private IReadOnlyList<WindroseMapPoint> ReadOrImportLocked(string gameDirectory)
    {
        var worldIslandId = ReadWorldIslandId(gameDirectory);
        var worldDirectory = ResolveWorldDirectory(gameDirectory, worldIslandId);
        var now = DateTimeOffset.UtcNow;
        if (_memoryCache is not null &&
            IsSameWorld(_memoryCache, worldIslandId, worldDirectory) &&
            now - _lastProbe < MemoryCacheProbeInterval)
        {
            return _memoryCache.PointsOfInterest;
        }

        var cachePath = CachePath(gameDirectory);
        var fileCache = ReadCache(cachePath);
        if (worldDirectory is null)
        {
            _lastProbe = now;
            _memoryCache = fileCache is not null && IsSameWorld(fileCache, worldIslandId, null)
                ? fileCache
                : null;
            return _memoryCache?.PointsOfInterest ?? Array.Empty<WindroseMapPoint>();
        }

        var fingerprint = CreateFingerprint(worldDirectory);
        if (fileCache is not null &&
            IsSameWorld(fileCache, worldIslandId, worldDirectory) &&
            string.Equals(fileCache.SourceFingerprint, fingerprint, StringComparison.Ordinal))
        {
            _lastProbe = now;
            _memoryCache = fileCache;
            return fileCache.PointsOfInterest;
        }

        var points = ScanWorldDirectory(worldDirectory);
        var cache = new StaticMapMarkerCache
        {
            WorldIslandId = worldIslandId,
            WorldDirectory = worldDirectory,
            SourceFingerprint = fingerprint,
            GeneratedAt = now,
            PointsOfInterest = points
        };
        WriteCache(cachePath, cache);
        _lastProbe = now;
        _memoryCache = cache;
        return cache.PointsOfInterest;
    }

    private static string CachePath(string gameDirectory)
    {
        return Path.Combine(gameDirectory, "windrose_plus_data", "wrsm_static_map_markers.json");
    }

    private static StaticMapMarkerCache? ReadCache(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize<StaticMapMarkerCache>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void WriteCache(string path, StaticMapMarkerCache cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? "");
            var tempPath = path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(cache, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsSameWorld(StaticMapMarkerCache cache, string worldIslandId, string? worldDirectory)
    {
        if (!string.Equals(cache.WorldIslandId, worldIslandId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return worldDirectory is null ||
            string.Equals(
                NormalizePath(cache.WorldDirectory),
                NormalizePath(worldDirectory),
                StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string value)
    {
        try
        {
            return Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static string ReadWorldIslandId(string gameDirectory)
    {
        var path = Path.Combine(gameDirectory, "R5", "ServerDescription.json");
        if (!File.Exists(path))
        {
            return "";
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return ReadNestedString(root, "ServerDescription_Persistent", "WorldIslandId") ??
                   ReadNestedString(root, "PersistentOptions", "WorldIslandId") ??
                   ReadString(root, "WorldIslandId") ??
                   "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return "";
        }
    }

    private static string? ReadNestedString(JsonElement root, string objectName, string propertyName)
    {
        return root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(objectName, out var nested) &&
            nested.ValueKind == JsonValueKind.Object
                ? ReadString(nested, propertyName)
                : null;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    private static string? ResolveWorldDirectory(string gameDirectory, string worldIslandId)
    {
        var saveProfiles = Path.Combine(gameDirectory, "R5", "Saved", "SaveProfiles");
        if (!Directory.Exists(saveProfiles))
        {
            return null;
        }

        try
        {
            var candidates = !string.IsNullOrWhiteSpace(worldIslandId)
                ? Directory
                    .EnumerateDirectories(saveProfiles, worldIslandId, SearchOption.AllDirectories)
                    .Where(IsWorldDirectory)
                    .ToArray()
                : Directory
                    .EnumerateFiles(saveProfiles, "WorldDescription.json", SearchOption.AllDirectories)
                    .Select(Path.GetDirectoryName)
                    .Where(path => !string.IsNullOrWhiteSpace(path))
                    .Cast<string>()
                    .Where(IsWorldDirectory)
                    .ToArray();

            return candidates
                .OrderBy(IsBackupWorldDirectory)
                .ThenByDescending(GetWorldDirectoryLastWriteUtc)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsWorldDirectory(string path)
    {
        return string.Equals(
            Path.GetFileName(Path.GetDirectoryName(path)),
            "Worlds",
            StringComparison.OrdinalIgnoreCase) &&
            HasWorldDataFiles(path);
    }

    private static bool HasWorldDataFiles(string path)
    {
        try
        {
            return File.Exists(Path.Combine(path, "WorldDescription.json")) ||
                   Directory.EnumerateFiles(path, "*.sst", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsBackupWorldDirectory(string path)
    {
        return path
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(static part => part.Contains("backup", StringComparison.OrdinalIgnoreCase));
    }

    private static DateTime GetWorldDirectoryLastWriteUtc(string path)
    {
        try
        {
            return Directory
                .EnumerateFiles(path)
                .Where(file => string.Equals(Path.GetExtension(file), ".sst", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(Path.GetFileName(file), "WorldDescription.json", StringComparison.OrdinalIgnoreCase))
                .Select(File.GetLastWriteTimeUtc)
                .DefaultIfEmpty(Directory.GetLastWriteTimeUtc(path))
                .Max();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    private static string CreateFingerprint(string worldDirectory)
    {
        try
        {
            var builder = new StringBuilder(StaticMarkerClassifierVersion);
            builder.Append('\n');
            foreach (var path in Directory
                .EnumerateFiles(worldDirectory)
                .Where(file => string.Equals(Path.GetExtension(file), ".sst", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(Path.GetFileName(file), "WorldDescription.json", StringComparison.OrdinalIgnoreCase))
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
            {
                var info = new FileInfo(path);
                builder
                    .Append(info.Name)
                    .Append('|')
                    .Append(info.Length)
                    .Append('|')
                    .Append(info.LastWriteTimeUtc.Ticks)
                    .Append('\n');
            }

            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static IReadOnlyList<WindroseMapPoint> ScanWorldDirectory(string worldDirectory)
    {
        var points = new List<WindroseMapPoint>();
        try
        {
            foreach (var path in Directory
                .EnumerateFiles(worldDirectory, "*.sst", SearchOption.TopDirectoryOnly)
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
            {
                ScanSstFile(path, points);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return WindroseMapPointMerger.Merge(points);
    }

    private static void ScanSstFile(string path, List<WindroseMapPoint> points)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[stream.Length];
            var offset = 0;
            while (offset < bytes.Length)
            {
                var read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var start = 0;
        while (true)
        {
            var index = IndexOf(bytes, WorldLocationToken, start);
            if (index < 0)
            {
                break;
            }

            if (TryCreateMarker(bytes, index) is { } point)
            {
                points.Add(point);
            }

            start = index + WorldLocationToken.Length;
        }
    }

    private static int IndexOf(byte[] bytes, byte[] token, int start)
    {
        if (start >= bytes.Length)
        {
            return -1;
        }

        var index = bytes.AsSpan(start).IndexOf(token);
        return index < 0 ? -1 : start + index;
    }

    private static WindroseMapPoint? TryCreateMarker(byte[] bytes, int locationIndex)
    {
        if (!TryReadWorldLocation(bytes, locationIndex, out var x, out var y, out var z))
        {
            return null;
        }

        var context = ReadMarkerContext(bytes, locationIndex);
        var recordContext = ReadRecordContext(bytes, locationIndex);
        var forwardContext = ReadForwardRecordContext(bytes, locationIndex);
        var marker = ClassifyMarker(context, recordContext, forwardContext);
        if (marker is null || !IsUsableWorldCoordinate(x, y, z, marker.Kind))
        {
            return null;
        }

        return new WindroseMapPoint(marker.Name, marker.Kind, x, y, z);
    }

    private static string ReadRecordContext(byte[] bytes, int locationIndex)
    {
        var contextStart = Math.Max(0, locationIndex - 1800);
        return Encoding.UTF8.GetString(bytes, contextStart, locationIndex - contextStart);
    }

    private static string ReadForwardRecordContext(byte[] bytes, int locationIndex)
    {
        var contextStart = locationIndex + WorldLocationToken.Length;
        if (contextStart >= bytes.Length)
        {
            return "";
        }

        var contextLength = Math.Min(bytes.Length - contextStart, ForwardRecordWindowChars);
        var context = Encoding.UTF8.GetString(bytes, contextStart, contextLength);
        var boundaryIndex = new[] { "_guid", "EndActorData", "WorldLocation" }
            .Select(boundary => context.IndexOf(boundary, StringComparison.OrdinalIgnoreCase))
            .Where(index => index > 0)
            .DefaultIfEmpty(-1)
            .Min();
        return boundaryIndex > 0 ? context[..boundaryIndex] : context;
    }

    private static string ReadMarkerContext(byte[] bytes, int locationIndex)
    {
        var contextStart = Math.Max(0, locationIndex - 1800);
        var beforeLocation = Encoding.UTF8.GetString(bytes, contextStart, locationIndex - contextStart);
        var focusedStart = 0;
        foreach (var boundary in new[] { "_meta ChangeRevision", "ActorData", "InstigatorId", "SpawnRecordId", "ItemParams" })
        {
            var index = beforeLocation.LastIndexOf(boundary, StringComparison.OrdinalIgnoreCase);
            if (index > focusedStart)
            {
                focusedStart = index;
            }
        }

        return focusedStart > 0 ? beforeLocation[focusedStart..] : beforeLocation;
    }

    private static bool TryReadWorldLocation(byte[] bytes, int locationIndex, out double x, out double y, out double z)
    {
        x = 0;
        y = 0;
        z = 0;
        if (locationIndex + 51 > bytes.Length)
        {
            return false;
        }

        x = BitConverter.ToDouble(bytes, locationIndex + 21);
        y = BitConverter.ToDouble(bytes, locationIndex + 32);
        z = BitConverter.ToDouble(bytes, locationIndex + 43);
        return IsReadableWorldCoordinate(x, y, z);
    }

    private static bool IsReadableWorldCoordinate(double x, double y, double z)
    {
        return double.IsFinite(x) &&
               double.IsFinite(y) &&
               double.IsFinite(z) &&
               Math.Abs(x) <= 2_500_000 &&
               Math.Abs(y) <= 2_500_000 &&
               Math.Abs(z) <= 10_000_000 &&
               (Math.Abs(x) >= 100 || Math.Abs(y) >= 100);
    }

    private static bool IsUsableWorldCoordinate(double x, double y, double z, string kind)
    {
        if (!IsReadableWorldCoordinate(x, y, z))
        {
            return false;
        }

        // Scenario POIs can carry large serialized Z values; map placement is driven by X/Y.
        return kind.Equals("location", StringComparison.OrdinalIgnoreCase) ||
               Math.Abs(z) <= 250_000;
    }

    private static MarkerDefinition? ClassifyMarker(string context, string recordContext, string forwardContext)
    {
        if (ContainsAny(
            context,
            "BP_PosthumousContainer",
            "DropInventory",
            "DeathContainer",
            "Pickup",
            "BuildingSave",
            "ConstructedBuilding"))
        {
            return null;
        }

        if (ContainsAny(
                context,
                "AncientDebrisSite",
                "AncientDebris",
                "Ancient Debris",
                "AncientScraps",
                "Ancient Scraps",
                "Resource_Iron_T03",
                "Resource_Iron_T3",
                "Ore_Iron_T03",
                "Ore_Iron_T3"))
        {
            return new MarkerDefinition("Ancient Debris Site", "resource");
        }

        if (ContainsAny(
            context,
            "CopperDeposit",
            "CopperCave",
            "CopperOreDeposit",
            "Resource_CopperOre",
            "CopperOre"))
        {
            return new MarkerDefinition("Copper Deposit", "resource");
        }

        if (ContainsAny(
            context,
            "IronCaverns",
            "IronCavern",
            "IronDeposit",
            "IronOreDeposit",
            "Resource_Iron_T02",
            "Resource_Iron_T2",
            "IronOre"))
        {
            return new MarkerDefinition("Iron Deposit", "resource");
        }

        if (ContainsAny(context, "FastTravelBell", "Fast Travel Bell", "TravelBell"))
        {
            return new MarkerDefinition("Fast Travel Bell", "fast-travel");
        }

        if (TryClassifyScenarioLocation(context, recordContext, forwardContext) is { } scenarioLocation)
        {
            return scenarioLocation;
        }

        return null;
    }

    private static MarkerDefinition? TryClassifyScenarioLocation(string context, string recordContext, string forwardContext)
    {
        if (!ContainsAny($"{context} {forwardContext}", "Scenario.Chest.Personal", "R5BLIslandChest", "ChestClass"))
        {
            return null;
        }

        var focusedRecordContext = recordContext.Length > ScenarioTagFocusedWindowChars
            ? recordContext[^ScenarioTagFocusedWindowChars..]
            : recordContext;
        if (TryClassifyTreasureMapLocationFromTags(forwardContext) is { } treasureMapMarker)
        {
            return treasureMapMarker;
        }

        if (ContainsAny($"{context} {focusedRecordContext} {forwardContext}", "BP_ChestVisual_Blackbeard", "ChestVisual_Blackbeard"))
        {
            return new MarkerDefinition("Ransacked Blackbeard Pirate Camp", "location");
        }

        if (ContainsAny(forwardContext, "CollectCounterTag", "OptionalPersonalLoot", "ChestClass") &&
            TryClassifyScenarioLocationFromTags(forwardContext) is { } currentRecordMarker)
        {
            return currentRecordMarker;
        }

        return TryClassifyScenarioLocationFromTags(focusedRecordContext);
    }

    private static MarkerDefinition? TryClassifyTreasureMapLocationFromTags(string context)
    {
        var tags = ScenarioTagRegex
            .Matches(context)
            .Reverse()
            .Select(match => match.Value.TrimEnd('.'))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
        {
            if (tag.StartsWith("Scenario.TreasureMap.", StringComparison.OrdinalIgnoreCase) &&
                CreateTreasureMapMarker(tag) is { } treasureMarker)
            {
                return treasureMarker;
            }
        }

        return null;
    }

    private static MarkerDefinition? TryClassifyScenarioLocationFromTags(string context)
    {
        var tags = ScenarioTagRegex
            .Matches(context)
            .Reverse()
            .Select(match => match.Value.TrimEnd('.'))
            .Where(tag => !tag.Contains(".Personal.", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
        {
            if (tag.StartsWith("Scenario.TreasureMap.", StringComparison.OrdinalIgnoreCase) &&
                CreateTreasureMapMarker(tag) is { } treasureMarker)
            {
                return treasureMarker;
            }

            if (IsScenarioLocationTag(tag) &&
                CreateScenarioLocationMarker(tag) is { } marker)
            {
                return marker;
            }
        }

        return null;
    }

    private static bool IsScenarioLocationTag(string tag)
    {
        return ContainsAny(
            tag,
            ".Treasure.",
            "Camp",
            "Ruin",
            "Dungeon",
            "Dungeons",
            "BossArena",
            "Cave",
            "Sacrificial",
            "Sacrifice",
            "Stargazer",
            "FireBowl",
            "Trial",
            "Circle",
            "Farm",
            "Smuggler",
            "Buccaneer",
            "DeadmanChest",
            "Fisherman",
            "Shipwreck",
            "Reefs");
    }

    private static MarkerDefinition? CreateTreasureMapMarker(string tag)
    {
        var parts = SplitScenarioTag(tag);
        var blackbeardIndex = Array.FindIndex(parts, part => part.Equals("Blackbeard", StringComparison.OrdinalIgnoreCase));
        if (blackbeardIndex >= 0 &&
            blackbeardIndex + 1 < parts.Length &&
            int.TryParse(parts[blackbeardIndex + 1], out var mapNumber))
        {
            return new MarkerDefinition($"Blackbeard Crew's {OrdinalWord(mapNumber)} Map", "location");
        }

        return new MarkerDefinition("Treasure Map Location", "location");
    }

    private static MarkerDefinition? CreateScenarioLocationMarker(string tag)
    {
        if (tag.Contains("GardenRuin", StringComparison.OrdinalIgnoreCase))
        {
            return new MarkerDefinition("Ransacked Blackbeard Pirate Camp", "location");
        }

        var parts = SplitScenarioTag(tag)
            .Skip(2)
            .Where(part => !part.Equals("CurrScore", StringComparison.OrdinalIgnoreCase))
            .Where(part => !int.TryParse(part, out _))
            .Where(part => !part.Equals("Easy", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (parts.Length == 0)
        {
            return null;
        }

        var words = new List<string>();
        foreach (var part in parts)
        {
            words.AddRange(ExpandScenarioPart(part));
        }

        var name = string.Join(" ", words.Where(word => !string.IsNullOrWhiteSpace(word))).Trim();
        return name.Length > 0 ? new MarkerDefinition(name, "location") : null;
    }

    private static string[] SplitScenarioTag(string tag)
    {
        return tag.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static IEnumerable<string> ExpandScenarioPart(string part)
    {
        if (part.Equals("HL", StringComparison.OrdinalIgnoreCase))
        {
            yield return "Highlands";
            yield break;
        }

        if (part.Equals("CJ", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("Ocean", StringComparison.OrdinalIgnoreCase))
        {
            yield break;
        }

        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["BB"] = "Blackbeard",
            ["BigCampBB"] = "Blackbeard Camp",
            ["SmallCampBB"] = "Blackbeard Camp",
            ["RockyCampBB"] = "Blackbeard Camp",
            ["BBGrove"] = "Blackbeard Grove",
            ["BigBattleRuin"] = "Big Battle Ruin",
            ["BossArena"] = "Boss Arena",
            ["CampPrison"] = "Prison Camp",
            ["CampShelf"] = "Shelf Camp",
            ["DeadmanChest"] = "Dead Man's Chest",
            ["FarmSacrifice"] = "Sacrificial Farm",
            ["FireBowlRuins"] = "Fire Bowl Ruins",
            ["GardenRuin"] = "Garden Ruin",
            ["GroveWolfCamp"] = "Wolf Camp",
            ["HabbitableRuin"] = "Habitable Ruin",
            ["PannoRuins"] = "Panno Ruins",
            ["PirateBeachCamp"] = "Pirate Beach Camp",
            ["PirateBeachCampPrison"] = "Pirate Prison Camp",
            ["UniversallRuin"] = "Ancient Ruin",
            ["BiggerBoat"] = "Shipwreck",
            ["BrigantineReefsUndead"] = "Undead Reef",
            ["BrigReefsUndead"] = "Undead Reef",
            ["BigMerchantReefs"] = "Merchant Reef"
        };
        if (replacements.TryGetValue(part, out var replacement))
        {
            yield return replacement;
            yield break;
        }

        foreach (var word in Regex
            .Replace(part, "([a-z])([A-Z])", "$1 $2")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            yield return word;
        }
    }

    private static string OrdinalWord(int value)
    {
        return value switch
        {
            1 => "First",
            2 => "Second",
            3 => "Third",
            4 => "Fourth",
            5 => "Fifth",
            6 => "Sixth",
            7 => "Seventh",
            8 => "Eighth",
            9 => "Ninth",
            10 => "Tenth",
            _ => $"{value}th"
        };
    }

    private static bool ContainsAny(string value, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (value.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record MarkerDefinition(string Name, string Kind);

    private sealed class StaticMapMarkerCache
    {
        public string WorldIslandId { get; set; } = "";
        public string WorldDirectory { get; set; } = "";
        public string SourceFingerprint { get; set; } = "";
        public DateTimeOffset GeneratedAt { get; set; }
        public IReadOnlyList<WindroseMapPoint> PointsOfInterest { get; set; } = Array.Empty<WindroseMapPoint>();
    }
}
