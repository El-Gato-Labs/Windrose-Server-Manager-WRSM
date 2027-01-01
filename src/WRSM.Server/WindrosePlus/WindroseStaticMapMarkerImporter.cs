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
    private const string StaticMarkerClassifierVersion = "static-marker-classifier-v11";
    private const byte BsonText = 0x02;
    private const byte BsonObject = 0x03;
    private const string PersonalChestTagPrefix = "Scenario.Chest.Personal.";

    // Loot left behind by a sunken ship or a dead player. It is gone once collected and does not mark a place.
    private static readonly string[] TemporaryContainers =
    [
        "BP_PosthumousContainer",
        "BP_ShipDropContainer",
        "BP_AIShipLootPickup"
    ];

    // Places whose chests carry a quest tag instead of a place tag are told apart by the loot table folder.
    private static readonly IReadOnlyDictionary<string, string> LocationByLootFolder =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CoastBigBattleRuins"] = "Big Battle Ruin",
            ["CoastCampShelf"] = "Shelf Camp",
            ["HighlandsCampsBig"] = "Highlands Blackbeard Camp",
            ["HighlandsCampsRocky"] = "Highlands Blackbeard Camp",
            ["HighlandsCampsSmall"] = "Highlands Blackbeard Camp",
            ["HighlandsDungeons"] = "Highlands Dungeon",
            ["HighlandsFirebowl"] = "Highlands Fire Bowl Ruins"
        };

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

        // Without a folder the cache can only vouch for a world that is named by id. A blank id says nothing about which
        // world the cache was built from, so it must not be served once the world can no longer be pinned down.
        return worldDirectory is null
            ? !string.IsNullOrWhiteSpace(worldIslandId)
            : string.Equals(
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

    // The live world folder under the shared locator rules: never a *_Backups copy or a stale legacy engine folder, and no
    // guessing when the id is blank and several worlds exist. Null means the markers cannot be attributed to a world.
    private static string? ResolveWorldDirectory(string gameDirectory, string worldIslandId)
    {
        try
        {
            return WindroseWorldLocator.LocateWorldDirectory(gameDirectory, worldIslandId).Path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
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
        var scan = new SaveScan();
        try
        {
            foreach (var path in Directory
                .EnumerateFiles(worldDirectory, "*.sst", SearchOption.TopDirectoryOnly)
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
            {
                ScanSstFile(path, scan);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return WindroseMapPointMerger.Merge(scan.Points());
    }

    private static void ScanSstFile(string path, SaveScan scan)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var record in WindroseSaveRecordReader.ReadDocuments(bytes, BsonText, "InstigatorId"))
        {
            scan.Add(record, CreateResourceMarker(record));
        }

        foreach (var record in WindroseSaveRecordReader.ReadDocuments(bytes, BsonObject, "Actor"))
        {
            scan.Add(record, CreateChestMarker(record));
        }

        foreach (var bell in WindroseSaveRecordReader.ReadBuildings(bytes, "DA_BI_Utilities_FastTravelBell_"))
        {
            if (IsUsableWorldCoordinate(bell.X, bell.Y, bell.Z))
            {
                // The second bell design is the one players build; the third stands in the towns the game places.
                scan.AddBell(bell, isTown: bell.ItemPath.EndsWith("_03", StringComparison.Ordinal));
            }
        }
    }

    private static WindroseMapPoint? CreateResourceMarker(IReadOnlyDictionary<string, object?> record)
    {
        // An item with an instigator was dropped there by a player.
        if (!string.IsNullOrEmpty(ReadText(record, "InstigatorId")))
        {
            return null;
        }

        var item = ReadText(record, "ItemsStack", "Item", "ItemParams");
        var name = item switch
        {
            _ when item.Contains("Resource_Iron_T03", StringComparison.OrdinalIgnoreCase) => "Ancient Debris Site",
            _ when item.Contains("Resource_Iron_T02", StringComparison.OrdinalIgnoreCase) => "Iron Deposit",
            _ when item.Contains("Resource_CopperOre", StringComparison.OrdinalIgnoreCase) => "Copper Deposit",
            _ => null
        };
        return name is null ? null : CreatePoint(name, "resource", ReadObject(record, "WorldLocation"));
    }

    private static WindroseMapPoint? CreateChestMarker(IReadOnlyDictionary<string, object?> record)
    {
        var chestClass = ReadText(record, "Chest", "ChestClass");
        if (chestClass.Length == 0 || ContainsAny(chestClass, TemporaryContainers))
        {
            return null;
        }

        return ClassifyChestLocation(record, chestClass) is { } name
            ? CreatePoint(name, "location", ReadObject(record, "Actor", "ActorData", "WorldLocation"))
            : null;
    }

    private static string? ClassifyChestLocation(IReadOnlyDictionary<string, object?> record, string chestClass)
    {
        var tags = new[]
        {
            ReadText(record, "CollectCounterTag", "TagName"),
            ReadText(record, "OptionalPersonalInventoryUniqueId", "TagName")
        };
        foreach (var tag in tags)
        {
            if (tag.StartsWith("Scenario.TreasureMap.", StringComparison.OrdinalIgnoreCase))
            {
                return CreateTreasureMapName(tag);
            }
        }

        var name = tags
            .Where(static tag => tag.StartsWith("Scenario.Chest.", StringComparison.OrdinalIgnoreCase) &&
                                 !tag.StartsWith(PersonalChestTagPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(CreateScenarioLocationName)
            .FirstOrDefault(static name => name is not null)
            ?? ReadLootFolderLocation(record);

        // Blackbeard's crew also leaves chests in dungeons, ruins and arenas, which keep their own name.
        return ContainsAny(chestClass, "ChestVisual_Blackbeard", "_BBChest_") &&
               (name is null || name.EndsWith("Camp", StringComparison.Ordinal))
            ? "Ransacked Blackbeard Pirate Camp"
            : name;
    }

    private static string? ReadLootFolderLocation(IReadOnlyDictionary<string, object?> record)
    {
        foreach (var field in new[] { "OptionalPersonalLoot", "OptionalSharedLoot" })
        {
            foreach (var folder in ReadText(record, field).Split('/'))
            {
                if (LocationByLootFolder.TryGetValue(folder, out var name))
                {
                    return name;
                }
            }
        }

        return null;
    }

    private static WindroseMapPoint? CreatePoint(string name, string kind, IReadOnlyDictionary<string, object?>? location)
    {
        return location is not null &&
               location.GetValueOrDefault("X") is double x &&
               location.GetValueOrDefault("Y") is double y &&
               location.GetValueOrDefault("Z") is double z &&
               IsUsableWorldCoordinate(x, y, z)
            ? new WindroseMapPoint(name, kind, x, y, z)
            : null;
    }

    // The inside of a cave or dungeon is built tens of kilometres above its island, so Z is no reason to leave it out.
    private static bool IsUsableWorldCoordinate(double x, double y, double z)
    {
        return double.IsFinite(x) &&
               double.IsFinite(y) &&
               double.IsFinite(z) &&
               Math.Abs(x) <= 2_500_000 &&
               Math.Abs(y) <= 2_500_000 &&
               Math.Abs(z) <= 10_000_000 &&
               (Math.Abs(x) >= 100 || Math.Abs(y) >= 100);
    }

    private static IReadOnlyDictionary<string, object?>? ReadObject(IReadOnlyDictionary<string, object?> record, params string[] path)
    {
        var current = record;
        foreach (var name in path)
        {
            if (current.GetValueOrDefault(name) is not IReadOnlyDictionary<string, object?> next)
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    private static string ReadText(IReadOnlyDictionary<string, object?> record, params string[] path)
    {
        return ReadObject(record, path[..^1])?.GetValueOrDefault(path[^1]) as string ?? "";
    }

    private static string CreateTreasureMapName(string tag)
    {
        var parts = SplitScenarioTag(tag);
        var blackbeardIndex = Array.FindIndex(parts, part => part.Equals("Blackbeard", StringComparison.OrdinalIgnoreCase));
        if (blackbeardIndex >= 0 &&
            blackbeardIndex + 1 < parts.Length &&
            int.TryParse(parts[blackbeardIndex + 1], out var mapNumber))
        {
            return $"Blackbeard Crew's {OrdinalWord(mapNumber)} Map";
        }

        return "Treasure Map Location";
    }

    private static string? CreateScenarioLocationName(string tag)
    {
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
        return name.Length > 0 ? name : null;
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
            ["Dungeons"] = "Dungeon",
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
            ["BigMerchantReefs"] = "Merchant Reef",
            ["KetchShelf"] = "Shipwreck",
            ["StrongCorruptedZone"] = "Corrupted Zone"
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

    // A save keeps older versions of a record until the game tidies the files up; only the newest one counts.
    private sealed class SaveScan
    {
        private readonly Dictionary<string, (long Revision, WindroseMapPoint? Point)> _records = new(StringComparer.Ordinal);
        private readonly List<WindroseMapPoint> _points = [];
        private readonly HashSet<(double X, double Y, double Z)> _bells = [];
        private readonly HashSet<(double X, double Y, double Z)> _towns = [];

        public void AddBell(WindroseSaveBuilding bell, bool isTown)
        {
            (isTown ? _towns : _bells).Add((bell.X, bell.Y, bell.Z));
        }

        public void Add(IReadOnlyDictionary<string, object?> record, WindroseMapPoint? point)
        {
            var id = ReadText(record, "_guid");
            if (id.Length == 0)
            {
                if (point is not null)
                {
                    _points.Add(point);
                }

                return;
            }

            var revision = ReadObject(record, "_meta")?.GetValueOrDefault("ChangeRevision") as long? ?? 0;
            if (!_records.TryGetValue(id, out var known) || revision >= known.Revision)
            {
                _records[id] = (revision, point);
            }
        }

        public IReadOnlyList<WindroseMapPoint> Points()
        {
            return
            [
                .. _points,
                .. _records.Values.Select(static record => record.Point).OfType<WindroseMapPoint>(),
                .. _bells.Order().Select(static at => new WindroseMapPoint("Fast Travel Bell", "fast-travel", at.X, at.Y, at.Z)),
                .. _towns.Order().Select(static (at, index) =>
                    new WindroseMapPoint($"Faction Town {index + 1}", "fast-travel", at.X, at.Y, at.Z))
            ];
        }
    }

    private sealed class StaticMapMarkerCache
    {
        public string WorldIslandId { get; set; } = "";
        public string WorldDirectory { get; set; } = "";
        public string SourceFingerprint { get; set; } = "";
        public DateTimeOffset GeneratedAt { get; set; }
        public IReadOnlyList<WindroseMapPoint> PointsOfInterest { get; set; } = Array.Empty<WindroseMapPoint>();
    }
}
