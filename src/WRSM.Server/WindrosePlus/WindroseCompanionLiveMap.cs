using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

public interface IWindroseCompanionLiveMapClient
{
    Task<WindroseLiveMap?> GetLiveMapAsync(CancellationToken cancellationToken = default);
}

public sealed class WindroseCompanionLiveMapClient : IWindroseCompanionLiveMapClient
{
    private readonly WrsmConfig _config;

    public WindroseCompanionLiveMapClient(WrsmConfig config)
    {
        _config = config;
    }

    public async Task<WindroseLiveMap?> GetLiveMapAsync(CancellationToken cancellationToken = default)
    {
        if (!_config.WindroseCompanion.Enabled ||
            string.IsNullOrWhiteSpace(_config.WindroseCompanion.WebSocketUrl) ||
            !Uri.TryCreate(_config.WindroseCompanion.WebSocketUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(_config.WindroseCompanion.TimeoutMilliseconds, 100, 2000));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(uri, timeoutCts.Token);
            var payload = await ReadMessageAsync(socket, timeoutCts.Token);
            return WindroseCompanionLiveMap.Parse(payload);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or TimeoutException or IOException or JsonException)
        {
            return null;
        }
    }

    private static async Task<string> ReadMessageAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return "";
            }

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
    }
}

public static class WindroseCompanionLiveMap
{
    public static WindroseLiveMap? Parse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var players = new List<WindrosePlayer>();
        var mobs = new List<WindroseMapPoint>();
        var points = new List<WindroseMapPoint>();

        if (TryReadObject(root, "player", out var playerElement) &&
            TryReadActor(playerElement, "Player", out var player))
        {
            players.Add(new WindrosePlayer(player.Name, true, player.X, player.Y, player.Z));
        }

        if (TryReadArray(root, "players", out var playersElement))
        {
            foreach (var item in playersElement.EnumerateArray())
            {
                if (TryReadActor(item, "Player", out var actor))
                {
                    players.Add(new WindrosePlayer(actor.Name, true, actor.X, actor.Y, actor.Z));
                }
            }
        }

        foreach (var arrayName in new[] { "nearbyActors", "actors", "entities", "points" })
        {
            if (!TryReadArray(root, arrayName, out var actorsElement))
            {
                continue;
            }

            foreach (var item in actorsElement.EnumerateArray())
            {
                if (!TryReadActor(item, "Actor", out var actor))
                {
                    continue;
                }

                var kind = NormalizePointKind(actor.Kind, actor.Name);
                if (kind == "mob")
                {
                    mobs.Add(new WindroseMapPoint(actor.Name, "mob", actor.X, actor.Y, actor.Z));
                }
                else
                {
                    points.Add(new WindroseMapPoint(actor.Name, kind, actor.X, actor.Y, actor.Z));
                }
            }
        }

        if (players.Count == 0 && mobs.Count == 0 && points.Count == 0)
        {
            return null;
        }

        return new WindroseLiveMap(players, mobs, points, ReadTimestamp(root));
    }

    private sealed record CompanionActor(string Name, string Kind, double X, double Y, double Z);

    private static bool TryReadActor(JsonElement element, string fallbackName, out CompanionActor actor)
    {
        actor = new CompanionActor("", "", 0, 0, 0);
        if (element.ValueKind != JsonValueKind.Object ||
            !TryReadCoordinates(element, out var x, out var y, out var z) ||
            !HasUsableWorldCoordinates(x, y))
        {
            return false;
        }

        var kind = ReadString(element, "kind") ??
            ReadString(element, "type") ??
            ReadString(element, "category") ??
            fallbackName;
        var name = ReadString(element, "name") ??
            ReadString(element, "displayName") ??
            ReadString(element, "id") ??
            kind;

        actor = new CompanionActor(name, kind, x, y, z);
        return true;
    }

    private static bool TryReadCoordinates(JsonElement element, out double x, out double y, out double z)
    {
        if (TryReadNumber(element, "x", out x) &&
            TryReadNumber(element, "y", out y))
        {
            _ = TryReadNumber(element, "z", out z);
            return true;
        }

        foreach (var propertyName in new[] { "position", "location", "worldPosition", "coords", "coordinates" })
        {
            if (TryReadObject(element, propertyName, out var nested) &&
                TryReadNumber(nested, "x", out x) &&
                TryReadNumber(nested, "y", out y))
            {
                _ = TryReadNumber(nested, "z", out z);
                return true;
            }
        }

        x = 0;
        y = 0;
        z = 0;
        return false;
    }

    private static long? ReadTimestamp(JsonElement root)
    {
        if (TryReadNumber(root, "timestamp", out var timestamp))
        {
            return (long)timestamp;
        }

        if (TryReadNumber(root, "ts", out var ts))
        {
            return (long)ts;
        }

        return null;
    }

    private static string NormalizePointKind(string kind, string name)
    {
        if (ContainsAny(kind, "ship", "boat", "brig", "ketch") ||
            ContainsAny(name, "ship", "boat", "brig", "ketch"))
        {
            return "ship";
        }

        if (ContainsAny(kind, "fasttravel", "fast-travel", "travel", "bell") ||
            ContainsAny(name, "fasttravel", "fast-travel", "travel", "bell"))
        {
            return "fast-travel";
        }

        if (ContainsAny(kind, "building", "foundation", "wall", "door", "crafting", "station") ||
            ContainsAny(name, "building", "foundation", "wall", "door", "crafting", "station"))
        {
            return "building";
        }

        if (ContainsAny(kind, "resource", "node", "mineral", "ore", "plant", "tree") ||
            ContainsAny(name, "resource", "node", "mineral", "ore", "plant", "tree"))
        {
            return "resource";
        }

        if (ContainsAny(kind, "pickup", "loot", "chest", "item") ||
            ContainsAny(name, "pickup", "loot", "chest", "item"))
        {
            return "pickup";
        }

        if (ContainsAny(kind, "mob", "enemy", "creature", "npc", "skeleton", "animal") ||
            ContainsAny(name, "skeleton", "ksant", "employee", "dodo", "crab", "crocodile"))
        {
            return "mob";
        }

        return "poi";
    }

    private static bool ContainsAny(string value, params string[] needles)
    {
        return needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryReadObject(JsonElement element, string propertyName, out JsonElement value)
    {
        return TryReadProperty(element, propertyName, out value) && value.ValueKind == JsonValueKind.Object;
    }

    private static bool TryReadArray(JsonElement element, string propertyName, out JsonElement value)
    {
        return TryReadProperty(element, propertyName, out value) && value.ValueKind == JsonValueKind.Array;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return TryReadProperty(element, propertyName, out var value)
            ? value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : value.ToString()
            : null;
    }

    private static bool TryReadNumber(JsonElement element, string propertyName, out double value)
    {
        if (!TryReadProperty(element, propertyName, out var property))
        {
            value = 0;
            return false;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetDouble(out value))
        {
            return true;
        }

        if (property.ValueKind == JsonValueKind.String &&
            double.TryParse(property.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryReadProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool HasUsableWorldCoordinates(double x, double y)
    {
        return double.IsFinite(x) &&
            double.IsFinite(y) &&
            (Math.Abs(x) >= 100 || Math.Abs(y) >= 100);
    }
}
