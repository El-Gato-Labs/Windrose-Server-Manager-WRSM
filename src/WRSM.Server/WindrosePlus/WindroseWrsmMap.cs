using System.Globalization;

namespace WRSM.Server.WindrosePlus;

public sealed record WindroseWrsmMapSnapshot(
    IReadOnlyList<WindrosePlayer> Players,
    IReadOnlyList<WindroseMapPoint> Mobs,
    IReadOnlyList<WindroseMapPoint> Resources);

public sealed record WindroseWrsmMapReadResult(WindroseWrsmMapSnapshot Snapshot, bool Available);

public static class WindroseWrsmMap
{
    public static async Task<WindroseWrsmMapSnapshot> ReadAsync(
        IWindrosePlusClient windrose,
        CancellationToken cancellationToken,
        TimeSpan? commandTimeout = null)
    {
        return (await TryReadAsync(windrose, cancellationToken, commandTimeout)).Snapshot;
    }

    public static async Task<WindroseWrsmMapReadResult> TryReadAsync(
        IWindrosePlusClient windrose,
        CancellationToken cancellationToken,
        TimeSpan? commandTimeout = null)
    {
        try
        {
            var result = commandTimeout.HasValue
                ? await WindrosePlusTimeout.RunAsync(
                    innerCt => windrose.SendRconAsync("wrsm.map", innerCt),
                    cancellationToken,
                    commandTimeout.Value)
                : await windrose.SendRconAsync("wrsm.map", cancellationToken);
            return result.Success
                ? new WindroseWrsmMapReadResult(Parse(result.Message), true)
                : new WindroseWrsmMapReadResult(Empty(), false);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return new WindroseWrsmMapReadResult(Empty(), false);
        }
    }

    public static WindroseWrsmMapSnapshot Parse(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return Empty();
        }

        var players = new List<WindrosePlayer>();
        var mobs = new List<WindroseMapPoint>();
        var resources = new List<WindroseMapPoint>();
        foreach (var rawLine in message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Split('|', StringSplitOptions.TrimEntries);
            if (parts.Length < 5 ||
                !TryParseDouble(parts[2], out var x) ||
                !TryParseDouble(parts[3], out var y) ||
                !TryParseDouble(parts[4], out var z))
            {
                continue;
            }

            var kind = NormalizeKind(parts[0], parts[1]);
            var name = string.IsNullOrWhiteSpace(parts[1]) ? kind : parts[1];
            if (!HasUsableWorldCoordinates(x, y) || IsUnrealObjectPlaceholder(name))
            {
                continue;
            }

            if (string.Equals(kind, "player", StringComparison.OrdinalIgnoreCase))
            {
                players.Add(new WindrosePlayer(name, true, x, y, z));
            }
            else if (kind == "mob")
            {
                mobs.Add(new WindroseMapPoint(name, "mob", x, y, z));
            }
            else
            {
                resources.Add(new WindroseMapPoint(name, kind, x, y, z));
            }
        }

        return new WindroseWrsmMapSnapshot(players, mobs, resources);
    }

    private static WindroseWrsmMapSnapshot Empty()
    {
        return new WindroseWrsmMapSnapshot(
            Array.Empty<WindrosePlayer>(),
            Array.Empty<WindroseMapPoint>(),
            Array.Empty<WindroseMapPoint>());
    }

    private static bool TryParseDouble(string value, out double result)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    private static bool HasUsableWorldCoordinates(double x, double y)
    {
        return double.IsFinite(x) &&
            double.IsFinite(y) &&
            (Math.Abs(x) >= 100 || Math.Abs(y) >= 100);
    }

    private static string NormalizeKind(string kind, string name)
    {
        if (string.Equals(kind, "player", StringComparison.OrdinalIgnoreCase))
        {
            return "player";
        }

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

    private static bool IsUnrealObjectPlaceholder(string value)
    {
        return value.StartsWith("FString:", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("UScriptStruct:", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("UObject:", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsReadFailure(Exception exception)
    {
        return exception is HttpRequestException or TaskCanceledException or TimeoutException or InvalidOperationException;
    }
}
