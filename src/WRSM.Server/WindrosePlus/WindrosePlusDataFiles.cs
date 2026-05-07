using System.Text.Json;
using System.Text.RegularExpressions;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

public interface IWindrosePlusDataFiles
{
    WindrosePlusHealth? ReadHealth();
    WindroseStatus? ReadStatus();
    IReadOnlyList<WindroseKnownPlayer> ReadKnownPlayers();
    WindroseMapInfo? ReadMapInfo();
    WindroseMapLayout? ReadMapLayout();
    WindroseMapLayout? ReadGeneratedTerrainLayout();
    WindroseLiveMap? ReadLiveMap();
    Task RememberPlayersAsync(IReadOnlyList<WindrosePlayer> players, CancellationToken cancellationToken = default);
    Task WriteWrsmLiveMapAsync(WindroseLiveMap liveMap, CancellationToken cancellationToken = default);
    Task WriteWrsmMapLayoutAsync(WindroseMapLayout layout, CancellationToken cancellationToken = default);
    WindroseMapTile? ReadMapTile(int zoom, int x, int y);
    IReadOnlyList<WindroseRconLogEntry>? ReadRconLog();
}

public sealed class WindrosePlusDataFiles : IWindrosePlusDataFiles
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex TextPlayerNamePattern = new(
        "(?:PlayerName|CharacterName|DisplayName|UserName|NickName|Name)\\s*[:=]\\s*\"?(?<name>[A-Za-z0-9 _.'\\-]{2,64})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly WrsmConfig _config;

    public WindrosePlusDataFiles(WrsmConfig config)
    {
        _config = config;
    }

    public WindrosePlusHealth? ReadHealth()
    {
        var status = ReadJson(DataPath("rcon_status.json"));
        if (status is null)
        {
            return ReadStatus() is { WindrosePlusVersion.Length: > 0 } snapshot
                ? new WindrosePlusHealth("ok", snapshot.WindrosePlusVersion)
                : null;
        }

        var root = status.RootElement;
        var state = ReadString(root, "state");
        var version = ReadString(root, "version");
        return string.IsNullOrWhiteSpace(state)
            ? null
            : new WindrosePlusHealth(state, version);
    }

    public WindroseStatus? ReadStatus()
    {
        var document = ReadJson(DataPath("server_status.json"));
        if (document is null)
        {
            return ReadConsolePlayerStatus(null, null, null);
        }

        var root = document.RootElement;
        if (!root.TryGetProperty("server", out var server))
        {
            return null;
        }

        var players = root.TryGetProperty("players", out var playersElement)
            ? ReadPlayers(playersElement)
            : Array.Empty<WindrosePlayer>();
        var multipliers = root.TryGetProperty("multipliers", out var multipliersElement)
            ? ReadMultipliers(multipliersElement)
            : new Dictionary<string, decimal>();
        var name = ReadString(server, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            name = string.IsNullOrWhiteSpace(_config.Operations.GameDirectory)
                ? "Windrose Dedicated Server"
                : Path.GetFileName(_config.Operations.GameDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        var timestamp = ReadInt64(root, "timestamp");
        var consolePlayers = ReadLatestConsolePlayers();
        var freshStatusPlayers = IsFreshLiveTimestamp(timestamp) ? players : Array.Empty<WindrosePlayer>();
        var useConsolePlayers = consolePlayers.Players.Count > 0 &&
            (!timestamp.HasValue || !consolePlayers.Timestamp.HasValue || consolePlayers.Timestamp.Value >= timestamp.Value);
        var playerSnapshot = useConsolePlayers
            ? consolePlayers.Players
            : freshStatusPlayers;
        var snapshotTimestamp = useConsolePlayers
            ? consolePlayers.Timestamp
            : timestamp;

        return new WindroseStatus(
            name,
            ReadString(server, "windrose_plus"),
            playerSnapshot,
            multipliers,
            snapshotTimestamp);
    }

    public IReadOnlyList<WindroseKnownPlayer> ReadKnownPlayers()
    {
        var players = new Dictionary<string, WindroseKnownPlayer>(StringComparer.OrdinalIgnoreCase);
        AddKnownPlayers(players, ReadKnownPlayersFile());
        AddKnownPlayers(players, ReadSavedPlayerNames().Select(static name => new WindroseKnownPlayer(name)));

        return players.Values
            .OrderByDescending(static player => player.LastSeenAt ?? DateTimeOffset.MinValue)
            .ThenBy(static player => player.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public WindroseMapInfo? ReadMapInfo()
    {
        var mapCoordsPath = DataPath("map_coords.json");
        var document = ReadJson(mapCoordsPath);
        if (document is null)
        {
            return null;
        }

        var root = document.RootElement;
        var islandBounds = root.TryGetProperty("island_bounds", out var island)
            ? new WindroseIslandBounds(
                ReadDouble(island, "min_x"),
                ReadDouble(island, "max_x"),
                ReadDouble(island, "min_y"),
                ReadDouble(island, "max_y"))
            : null;

        return new WindroseMapInfo(
            Ready: true,
            Error: null,
            Generation: new
            {
                generatedAt = File.GetLastWriteTimeUtc(mapCoordsPath)
            },
            WorldMinX: ReadDouble(root, "world_min_x"),
            WorldMaxX: ReadDouble(root, "world_max_x"),
            WorldMinY: ReadDouble(root, "world_min_y"),
            WorldMaxY: ReadDouble(root, "world_max_y"),
            TileSize: ReadInt32(root, "tile_size"),
            MaxZoom: ReadInt32(root, "max_zoom"),
            IslandBounds: islandBounds);
    }

    public WindroseMapLayout? ReadMapLayout()
    {
        var layout = ReadMapLayoutJson(DataPath("wrsm_world_layout.json"));
        if (layout is { Landmasses.Count: > 0 })
        {
            return layout;
        }

        return null;
    }

    public WindroseMapLayout? ReadGeneratedTerrainLayout()
    {
        return ReadTerrainLayout();
    }

    public WindroseLiveMap? ReadLiveMap()
    {
        var live = ReadWrsmLiveMapFile() ?? ReadLiveMapFile();
        var latestWrsmMap = ReadLatestWrsmMap();
        if (live is null && latestWrsmMap is null)
        {
            return null;
        }

        var players = live?.Players.Count > 0
            ? live.Players
            : latestWrsmMap?.Players.Count > 0
                ? latestWrsmMap.Players
                : Array.Empty<WindrosePlayer>();
        var mobs = live?.Mobs.Count > 0
            ? live.Mobs
            : latestWrsmMap?.Mobs ?? Array.Empty<WindroseMapPoint>();
        var points = WindroseMapPointMerger.Merge(
            live?.PointsOfInterest,
            live?.Nodes,
            latestWrsmMap?.Resources);

        return new WindroseLiveMap(players, mobs, points, live?.Timestamp);
    }

    public async Task RememberPlayersAsync(IReadOnlyList<WindrosePlayer> players, CancellationToken cancellationToken = default)
    {
        var friendlyPlayers = players
            .Where(static player => IsDisplayablePlayerName(player.Name))
            .ToArray();
        if (friendlyPlayers.Length == 0)
        {
            return;
        }

        var known = new Dictionary<string, WindroseKnownPlayer>(StringComparer.OrdinalIgnoreCase);
        AddKnownPlayers(known, ReadKnownPlayersFile());
        var now = DateTimeOffset.UtcNow;
        foreach (var player in friendlyPlayers)
        {
            known[player.Name] = new WindroseKnownPlayer(player.Name, player.RconName, now);
        }

        var directory = DataPath("");
        Directory.CreateDirectory(directory);
        var path = DataPath("wrsm_known_players.json");
        var tempPath = path + ".tmp";
        var json = JsonSerializer.Serialize(
            new ScopedKnownPlayerFile
            {
                Scope = CreateKnownPlayerScope(),
                Players = known.Values
                .OrderBy(static player => player.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            },
            JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, cancellationToken);
        File.Move(tempPath, path, overwrite: true);
    }

    public async Task WriteWrsmLiveMapAsync(WindroseLiveMap liveMap, CancellationToken cancellationToken = default)
    {
        var directory = DataPath("");
        Directory.CreateDirectory(directory);
        var path = DataPath("wrsm_live_map.json");
        var tempPath = path + ".tmp";
        var json = JsonSerializer.Serialize(liveMap, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, cancellationToken);
        File.Move(tempPath, path, overwrite: true);
    }

    public async Task WriteWrsmMapLayoutAsync(WindroseMapLayout layout, CancellationToken cancellationToken = default)
    {
        if (layout.Landmasses.Count == 0)
        {
            return;
        }

        var directory = DataPath("");
        Directory.CreateDirectory(directory);
        var path = DataPath("wrsm_world_layout.json");
        var tempPath = path + ".tmp";
        var json = JsonSerializer.Serialize(layout, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, cancellationToken);
        File.Move(tempPath, path, overwrite: true);
    }

    public WindroseMapTile? ReadMapTile(int zoom, int x, int y)
    {
        var path = Path.Combine(DataPath("map_tiles"), zoom.ToString(), $"{x}-{y}.png");
        if (!File.Exists(path))
        {
            return null;
        }

        return new WindroseMapTile(File.ReadAllBytes(path), "image/png");
    }

    public IReadOnlyList<WindroseRconLogEntry>? ReadRconLog()
    {
        var document = ReadJson(DataPath("console_history.json"));
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var entries = new List<WindroseRconLogEntry>();
        foreach (var entry in document.RootElement.EnumerateArray())
        {
            entries.Add(new WindroseRconLogEntry(
                ReadString(entry, "command"),
                ReadString(entry, "status"),
                ReadString(entry, "message"),
                ReadUnixTimestamp(entry, "timestamp")));
        }

        entries.Reverse();
        return entries.Take(100).ToArray();
    }

    private WindroseLiveMap? ReadLiveMapFile()
    {
        var document = ReadJson(DataPath("livemap_data.json"));
        if (document is null)
        {
            return null;
        }

        var root = document.RootElement;
        return new WindroseLiveMap(
            root.TryGetProperty("players", out var players) ? ReadPlayers(players) : [],
            root.TryGetProperty("mobs", out var mobs) ? ReadMapPoints(mobs, "mob") : [],
            root.TryGetProperty("pointsOfInterest", out var points) ? ReadMapPoints(points, "poi") : [],
            ReadInt64(root, "timestamp"))
        {
            Nodes = root.TryGetProperty("nodes", out var nodes) ? ReadMapPoints(nodes, "resource") : []
        };
    }

    private IReadOnlyList<WindroseKnownPlayer> ReadKnownPlayersFile()
    {
        var document = ReadJson(DataPath("wrsm_known_players.json"));
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return Array.Empty<WindroseKnownPlayer>();
        }

        try
        {
            var file = JsonSerializer.Deserialize<ScopedKnownPlayerFile>(
                document.RootElement.GetRawText(),
                JsonOptions);
            if (file is null || !KnownPlayerScopeMatches(file.Scope, CreateKnownPlayerScope()))
            {
                return Array.Empty<WindroseKnownPlayer>();
            }

            return file.Players;
        }
        catch (JsonException)
        {
            return Array.Empty<WindroseKnownPlayer>();
        }
    }

    private IReadOnlyList<string> ReadSavedPlayerNames()
    {
        var saveProfiles = Path.Combine(_config.Operations.GameDirectory, "R5", "Saved", "SaveProfiles");
        if (string.IsNullOrWhiteSpace(_config.Operations.GameDirectory) || !Directory.Exists(saveProfiles))
        {
            return Array.Empty<string>();
        }

        var worldDirectories = ResolveSelectedWorldDirectories(saveProfiles, ReadServerDescriptionIdentity().WorldIslandId);
        if (worldDirectories.Count == 0)
        {
            return Array.Empty<string>();
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Temporary
            };
            foreach (var file in worldDirectories
                         .SelectMany(directory => Directory.EnumerateFiles(directory, "*", options))
                         .Where(static file => !IsIgnoredSaveProfilePath(file))
                         .Where(IsLikelyPlayerMetadataFile)
                         .Take(250))
            {
                AddSavedPlayerNames(names, file);
            }
        }
        catch (IOException)
        {
            return names.ToArray();
        }
        catch (UnauthorizedAccessException)
        {
            return names.ToArray();
        }

        return names
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<string> ResolveSelectedWorldDirectories(string saveProfiles, string worldIslandId)
    {
        if (string.IsNullOrWhiteSpace(worldIslandId))
        {
            return Array.Empty<string>();
        }

        try
        {
            return Directory
                .EnumerateDirectories(saveProfiles, worldIslandId, SearchOption.AllDirectories)
                .Where(IsWorldDirectory)
                .OrderBy(IsBackupWorldDirectory)
                .ThenByDescending(GetWorldDirectoryLastWriteUtc)
                .ToArray();
        }
        catch (IOException)
        {
            return Array.Empty<string>();
        }
        catch (UnauthorizedAccessException)
        {
            return Array.Empty<string>();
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
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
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
        catch (IOException)
        {
            return DateTime.MinValue;
        }
        catch (UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }

    private static bool IsLikelyPlayerMetadataFile(string path)
    {
        FileInfo file;
        try
        {
            file = new FileInfo(path);
            if (!file.Exists || file.Length > 2 * 1024 * 1024)
            {
                return false;
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        var name = file.Name;
        var extension = file.Extension;
        var likelyName =
            name.Contains("player", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("profile", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("account", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("character", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("user", StringComparison.OrdinalIgnoreCase);
        return likelyName && (
            string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".log", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".sav", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsIgnoredSaveProfilePath(string path)
    {
        return path.Contains($"{Path.DirectorySeparatorChar}Default_Backups{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
               path.Contains($"{Path.AltDirectorySeparatorChar}Default_Backups{Path.AltDirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
    }

    private static void AddSavedPlayerNames(HashSet<string> names, string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                ReadJsonPlayerNames(document.RootElement, names);
            }
            catch (JsonException)
            {
                ReadTextPlayerNames(text, names);
            }

            return;
        }

        ReadTextPlayerNames(text, names);
    }

    private static void ReadJsonPlayerNames(JsonElement element, HashSet<string> names)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String &&
                        IsPlayerNameProperty(property.Name) &&
                        IsDisplayablePlayerName(property.Value.GetString()))
                    {
                        names.Add(property.Value.GetString()!);
                    }

                    ReadJsonPlayerNames(property.Value, names);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    ReadJsonPlayerNames(item, names);
                }

                break;
        }
    }

    private static void ReadTextPlayerNames(string text, HashSet<string> names)
    {
        foreach (Match match in TextPlayerNamePattern.Matches(text))
        {
            var value = match.Groups["name"].Value.Trim();
            if (IsDisplayablePlayerName(value))
            {
                names.Add(value);
            }
        }
    }

    private static bool IsPlayerNameProperty(string name)
    {
        return name.Contains("playerName", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("characterName", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("displayName", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("userName", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("nickName", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "name", StringComparison.OrdinalIgnoreCase);
    }

    private KnownPlayerScope CreateKnownPlayerScope()
    {
        var identity = ReadServerDescriptionIdentity();
        return new KnownPlayerScope
        {
            GameDirectory = NormalizeScopePath(_config.Operations.GameDirectory),
            PersistentServerId = identity.PersistentServerId,
            WorldIslandId = identity.WorldIslandId
        };
    }

    private static bool KnownPlayerScopeMatches(KnownPlayerScope actual, KnownPlayerScope expected)
    {
        return string.Equals(actual.GameDirectory, expected.GameDirectory, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(actual.PersistentServerId, expected.PersistentServerId, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(actual.WorldIslandId, expected.WorldIslandId, StringComparison.OrdinalIgnoreCase);
    }

    private (string PersistentServerId, string WorldIslandId) ReadServerDescriptionIdentity()
    {
        if (string.IsNullOrWhiteSpace(_config.Operations.GameDirectory))
        {
            return ("", "");
        }

        var path = Path.Combine(_config.Operations.GameDirectory, "R5", "ServerDescription.json");
        try
        {
            if (!File.Exists(path))
            {
                return ("", "");
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return (
                ReadNestedString(root, "ServerDescription_Persistent", "PersistentServerId") ??
                ReadNestedString(root, "PersistentOptions", "PersistentServerId") ??
                ReadString(root, "PersistentServerId"),
                ReadNestedString(root, "ServerDescription_Persistent", "WorldIslandId") ??
                ReadNestedString(root, "PersistentOptions", "WorldIslandId") ??
                ReadString(root, "WorldIslandId"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return ("", "");
        }
    }

    private static string? ReadNestedString(JsonElement element, string objectName, string propertyName)
    {
        return element.TryGetProperty(objectName, out var nested) && nested.ValueKind == JsonValueKind.Object
            ? ReadString(nested, propertyName)
            : null;
    }

    private static string NormalizeScopePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "";
        }

        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static void AddKnownPlayers(
        Dictionary<string, WindroseKnownPlayer> players,
        IEnumerable<WindroseKnownPlayer> incoming)
    {
        foreach (var player in incoming)
        {
            if (!IsDisplayablePlayerName(player.Name))
            {
                continue;
            }

            if (!players.TryGetValue(player.Name, out var existing) ||
                (player.LastSeenAt ?? DateTimeOffset.MinValue) >= (existing.LastSeenAt ?? DateTimeOffset.MinValue))
            {
                var name = player.Name.Trim();
                players[name] = player with { Name = name };
            }
        }
    }

    private static bool IsDisplayablePlayerName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var value = name.Trim();
        if (value.Length is < 2 or > 64 ||
            value.StartsWith("BP_", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("Default", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("Online (", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return value.All(static character =>
            char.IsLetterOrDigit(character) ||
            character is ' ' or '_' or '-' or '\'' or '.');
    }

    private WindroseLiveMap? ReadWrsmLiveMapFile()
    {
        var liveMap = ReadLiveMapJson(DataPath("wrsm_live_map.json"));
        if (liveMap is null)
        {
            return null;
        }

        var maxAgeSeconds = Math.Clamp(_config.LiveMapRelay.MaxAgeSeconds, 1, 60);
        if (liveMap.Timestamp is long timestamp &&
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp <= maxAgeSeconds &&
            HasLiveMapEntities(liveMap))
        {
            return liveMap;
        }

        return null;
    }

    private WindroseMapLayout? ReadMapLayoutJson(string path)
    {
        var document = ReadJson(path);
        if (document is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<WindroseMapLayout>(document.RootElement.GetRawText(), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private WindroseMapLayout? ReadTerrainLayout()
    {
        var terrain = ReadTerrainV17Layout();
        if (terrain is { Landmasses.Count: > 0 })
        {
            return terrain;
        }

        return ReadTerrainProbeLayout();
    }

    private WindroseMapLayout? ReadTerrainV17Layout()
    {
        var path = DataPath("terrain_v17.json");
        var document = ReadJson(path);
        if (document is null ||
            !document.RootElement.TryGetProperty("components", out var components) ||
            components.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var scales = ReadTerrainV17Scales(document.RootElement);
        var landmasses = new List<WindroseMapLandmass>();
        foreach (var component in components.EnumerateArray())
        {
            var wx = ReadDouble(component, "wx");
            var wy = ReadDouble(component, "wy");
            var maxZ = ReadDouble(component, "maxZ");
            var res = ReadInt32(component, "res");
            if (!wx.HasValue || !wy.HasValue || !res.HasValue || res.Value < 2 || (maxZ.HasValue && maxZ.Value <= 1))
            {
                continue;
            }

            var landscapeIndex = ReadInt32(component, "l") ?? 0;
            var scale = scales.TryGetValue(landscapeIndex, out var terrainScale) ? terrainScale : 100;
            var width = (res.Value - 1) * scale;
            var height = (res.Value - 1) * scale;
            if (width <= 0 || height <= 0)
            {
                continue;
            }

            var sectionX = ReadInt32(component, "sx") ?? 0;
            var sectionY = ReadInt32(component, "sy") ?? 0;
            landmasses.Add(new WindroseMapLandmass(
                $"Terrain {landscapeIndex}:{sectionX},{sectionY}",
                "terrain-cell",
                wx.Value + width / 2,
                wy.Value + height / 2,
                width,
                height));
        }

        return landmasses.Count == 0
            ? null
            : new WindroseMapLayout("terrain-v17", File.GetLastWriteTimeUtc(path), landmasses);
    }

    private WindroseMapLayout? ReadTerrainProbeLayout()
    {
        var path = DataPath("terrain_probe.json");
        var document = ReadJson(path);
        if (document is null ||
            !document.RootElement.TryGetProperty("landscapes", out var landscapes) ||
            landscapes.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var landmasses = new List<WindroseMapLandmass>();
        var index = 0;
        foreach (var landscape in landscapes.EnumerateArray())
        {
            index++;
            var x = ReadDouble(landscape, "x");
            var y = ReadDouble(landscape, "y");
            var scale = ReadDouble(landscape, "scale_x") ?? 100;
            if (!x.HasValue || !y.HasValue)
            {
                continue;
            }

            var size = 765 * scale;
            landmasses.Add(new WindroseMapLandmass(
                $"Landscape {index}",
                "terrain-probe",
                x.Value + size / 2,
                y.Value + size / 2,
                size,
                size));
        }

        return landmasses.Count == 0
            ? null
            : new WindroseMapLayout("terrain-probe", File.GetLastWriteTimeUtc(path), landmasses);
    }

    private static Dictionary<int, double> ReadTerrainV17Scales(JsonElement root)
    {
        var scales = new Dictionary<int, double>();
        if (!root.TryGetProperty("landscapes", out var landscapes) || landscapes.ValueKind != JsonValueKind.Array)
        {
            return scales;
        }

        var index = 0;
        foreach (var landscape in landscapes.EnumerateArray())
        {
            scales[index] = ReadDouble(landscape, "sx") ?? 100;
            index++;
        }

        return scales;
    }

    private WindroseLiveMap? ReadLiveMapJson(string path)
    {
        var document = ReadJson(path);
        if (document is null)
        {
            return null;
        }

        var root = document.RootElement;
        return new WindroseLiveMap(
            root.TryGetProperty("players", out var players) ? ReadPlayers(players) : [],
            root.TryGetProperty("mobs", out var mobs) ? ReadMapPoints(mobs, "mob") : [],
            root.TryGetProperty("pointsOfInterest", out var points) ? ReadMapPoints(points, "poi") : [],
            ReadInt64(root, "timestamp"))
        {
            Nodes = root.TryGetProperty("nodes", out var nodes) ? ReadMapPoints(nodes, "resource") : []
        };
    }

    private static bool HasLiveMapEntities(WindroseLiveMap liveMap)
    {
        return liveMap.Players.Count > 0 ||
               liveMap.Mobs.Count > 0 ||
               liveMap.PointsOfInterest.Count > 0 ||
               liveMap.Nodes.Count > 0;
    }

    private WindroseWrsmMapSnapshot? ReadLatestWrsmMap()
    {
        var document = ReadJson(DataPath("console_history.json"));
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var entry in document.RootElement.EnumerateArray().Reverse())
        {
            if (string.Equals(ReadString(entry, "status"), "ok", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ReadString(entry, "command"), "wrsm.map", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = WindroseWrsmMap.Parse(ReadString(entry, "message"));
                if (parsed.Players.Count > 0 || parsed.Mobs.Count > 0 || parsed.Resources.Count > 0)
                {
                    return parsed;
                }
            }
        }

        return null;
    }

    private WindroseStatus? ReadConsolePlayerStatus(string? name, string? windrosePlusVersion, long? timestamp)
    {
        var consolePlayers = ReadLatestConsolePlayers();
        if (consolePlayers.Players.Count == 0)
        {
            return null;
        }

        return new WindroseStatus(
            string.IsNullOrWhiteSpace(name) ? "Windrose Dedicated Server" : name,
            windrosePlusVersion ?? "",
            consolePlayers.Players,
            new Dictionary<string, decimal>(),
            timestamp ?? consolePlayers.Timestamp);
    }

    private (IReadOnlyList<WindrosePlayer> Players, long? Timestamp) ReadLatestConsolePlayers()
    {
        var document = ReadJson(DataPath("console_history.json"));
        if (document is null || document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return (Array.Empty<WindrosePlayer>(), null);
        }

        IReadOnlyList<WindrosePlayer> displayPlayers = Array.Empty<WindrosePlayer>();
        IReadOnlyList<WindrosePlayer> rconPlayers = Array.Empty<WindrosePlayer>();
        long? latestTimestamp = null;
        foreach (var entry in document.RootElement.EnumerateArray())
        {
            if (!string.Equals(ReadString(entry, "status"), "ok", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var command = ReadString(entry, "command");
            var timestamp = ReadInt64(entry, "timestamp");
            if (!IsFreshLiveTimestamp(timestamp))
            {
                continue;
            }

            var message = ReadString(entry, "message");
            if (string.Equals(command, "wrsm.players", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = WindroseLivePlayers.ParseWrsmPlayers(message);
                if (parsed.Count > 0)
                {
                    displayPlayers = parsed;
                    latestTimestamp = MaxTimestamp(latestTimestamp, timestamp);
                }
            }
            else if (string.Equals(command, "wp.players", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = WindroseLivePlayers.Parse(message);
                if (parsed.Count > 0)
                {
                    rconPlayers = parsed;
                    latestTimestamp = MaxTimestamp(latestTimestamp, timestamp);
                }
            }
        }

        var players = WindroseLivePlayers.Merge(displayPlayers, rconPlayers);
        return (players, latestTimestamp);
    }

    private bool IsFreshLiveTimestamp(long? timestamp)
    {
        if (!timestamp.HasValue)
        {
            return false;
        }

        var maxAgeSeconds = Math.Clamp(Math.Max(30, _config.LiveMapRelay.MaxAgeSeconds), 30, 300);
        var ageSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp.Value;
        return ageSeconds >= 0 && ageSeconds <= maxAgeSeconds;
    }

    private static long? MaxTimestamp(long? left, long? right)
    {
        return left.HasValue && right.HasValue
            ? Math.Max(left.Value, right.Value)
            : left ?? right;
    }

    private static IReadOnlyList<WindrosePlayer> ReadPlayers(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<WindrosePlayer>();
        }

        return JsonSerializer.Deserialize<IReadOnlyList<WindrosePlayer>>(element.GetRawText(), JsonOptions) ??
            Array.Empty<WindrosePlayer>();
    }

    private static IReadOnlyList<WindroseMapPoint> ReadMapPoints(JsonElement element, string fallbackKind)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<WindroseMapPoint>();
        }

        var points = new List<WindroseMapPoint>();
        foreach (var point in element.EnumerateArray())
        {
            var x = ReadDouble(point, "x");
            var y = ReadDouble(point, "y");
            var z = ReadDouble(point, "z");
            if (!x.HasValue || !y.HasValue || !z.HasValue)
            {
                continue;
            }

            points.Add(new WindroseMapPoint(
                ReadString(point, "name", fallbackKind),
                ReadString(point, "kind", fallbackKind),
                x.Value,
                y.Value,
                z.Value));
        }

        return points;
    }

    private static IReadOnlyDictionary<string, decimal> ReadMultipliers(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new Dictionary<string, decimal>();
        }

        var values = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.TryGetDecimal(out var value))
            {
                values[property.Name] = value;
            }
        }

        return values;
    }

    private JsonDocument? ReadJson(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonDocument.Parse(File.ReadAllText(path))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private string DataPath(string fileName)
    {
        return Path.Combine(_config.Operations.GameDirectory, "windrose_plus_data", fileName);
    }

    private sealed class ScopedKnownPlayerFile
    {
        public KnownPlayerScope Scope { get; set; } = new();
        public WindroseKnownPlayer[] Players { get; set; } = [];
    }

    private sealed class KnownPlayerScope
    {
        public string GameDirectory { get; set; } = "";
        public string PersistentServerId { get; set; } = "";
        public string WorldIslandId { get; set; } = "";
    }

    private static string ReadString(JsonElement element, string name, string fallback = "")
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;
    }

    private static double? ReadDouble(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.TryGetDouble(out var result) ? result : null;
    }

    private static int? ReadInt32(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : null;
    }

    private static long? ReadInt64(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.TryGetInt64(out var result) ? result : null;
    }

    private static DateTimeOffset? ReadUnixTimestamp(JsonElement element, string name)
    {
        var timestamp = ReadInt64(element, name);
        if (!timestamp.HasValue)
        {
            return null;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(timestamp.Value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
