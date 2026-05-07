using System.Globalization;

namespace WRSM.Server.WindrosePlus;

public static class WindroseLivePlayers
{
    public static async Task<IReadOnlyList<WindrosePlayer>> ReadAsync(
        IWindrosePlusClient windrose,
        CancellationToken cancellationToken,
        TimeSpan? commandTimeout = null)
    {
        return (await TryReadAsync(windrose, cancellationToken, commandTimeout)).Players;
    }

    public static async Task<WindroseLivePlayerReadResult> TryReadAsync(
        IWindrosePlusClient windrose,
        CancellationToken cancellationToken,
        TimeSpan? commandTimeout = null)
    {
        var displayPlayersTask = ReadCommandAsync(windrose, "wrsm.players", ParseWrsmPlayers, cancellationToken, commandTimeout);
        var rconPlayersTask = ReadCommandAsync(windrose, "wp.players", Parse, cancellationToken, commandTimeout);
        await Task.WhenAll(displayPlayersTask, rconPlayersTask);

        var displayPlayers = await displayPlayersTask;
        var rconPlayers = await rconPlayersTask;
        var available = displayPlayers.Succeeded || rconPlayers.Succeeded;
        if (displayPlayers.Players.Count > 0)
        {
            return new WindroseLivePlayerReadResult(Merge(displayPlayers.Players, rconPlayers.Players), available);
        }

        return new WindroseLivePlayerReadResult(rconPlayers.Players, available);
    }

    public static IReadOnlyList<WindrosePlayer> Merge(
        IReadOnlyList<WindrosePlayer>? displayPlayers,
        IReadOnlyList<WindrosePlayer>? livePlayers)
    {
        var display = displayPlayers ?? Array.Empty<WindrosePlayer>();
        var live = livePlayers ?? Array.Empty<WindrosePlayer>();
        if (live.Count == 0)
        {
            return display;
        }

        if (display.Count == 0)
        {
            return live;
        }

        var merged = new List<WindrosePlayer>(Math.Max(display.Count, live.Count));
        var usedLive = new bool[live.Count];
        for (var i = 0; i < display.Count; i++)
        {
            var player = display[i];
            var liveIndex = FindLiveIndexByName(live, usedLive, player.Name);
            if (liveIndex < 0)
            {
                liveIndex = FindNearestLiveIndex(live, usedLive, player);
            }

            if (liveIndex < 0 && live.Count == display.Count && !usedLive[i])
            {
                liveIndex = i;
            }

            if (liveIndex >= 0)
            {
                usedLive[liveIndex] = true;
                merged.Add(WithDisplayName(player, live[liveIndex]));
            }
            else
            {
                merged.Add(player);
            }
        }

        for (var i = 0; i < live.Count; i++)
        {
            if (!usedLive[i])
            {
                merged.Add(live[i]);
            }
        }

        return merged;
    }

    public static bool TryResolveRconName(
        string displayName,
        IReadOnlyList<WindrosePlayer>? displayPlayers,
        IReadOnlyList<WindrosePlayer>? livePlayers,
        out string rconName)
    {
        var live = livePlayers ?? Array.Empty<WindrosePlayer>();
        foreach (var player in live)
        {
            if (Matches(player.Name, displayName) || Matches(player.RconName, displayName))
            {
                rconName = player.RconName ?? player.Name;
                return true;
            }
        }

        foreach (var player in Merge(displayPlayers, live))
        {
            if (Matches(player.Name, displayName) && !string.IsNullOrWhiteSpace(player.RconName))
            {
                rconName = player.RconName;
                return true;
            }
        }

        rconName = "";
        return false;
    }

    public static bool HasFriendlyNames(IReadOnlyList<WindrosePlayer> players)
    {
        return players.Any(static player =>
            string.IsNullOrWhiteSpace(player.RconName) ||
            !string.Equals(player.Name, player.RconName, StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<WindrosePlayer> Parse(string? message)
    {
        if (string.IsNullOrWhiteSpace(message) ||
            message.Contains("No players online", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<WindrosePlayer>();
        }

        var players = new List<WindrosePlayer>();
        foreach (var rawLine in message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!TryParseLine(line, out var player))
            {
                continue;
            }

            players.Add(player);
        }

        return players;
    }

    public static IReadOnlyList<WindrosePlayer> ParseWrsmPlayers(string? message)
    {
        if (string.IsNullOrWhiteSpace(message) ||
            message.Contains("no players online", StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<WindrosePlayer>();
        }

        var players = new List<WindrosePlayer>();
        foreach (var rawLine in message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("[WRSM]", StringComparison.OrdinalIgnoreCase) ||
                !TryParseWrsmLine(line, out var player))
            {
                continue;
            }

            players.Add(player);
        }

        return players;
    }

    private static async Task<(IReadOnlyList<WindrosePlayer> Players, bool Succeeded)> ReadCommandAsync(
        IWindrosePlusClient windrose,
        string command,
        Func<string?, IReadOnlyList<WindrosePlayer>> parser,
        CancellationToken cancellationToken,
        TimeSpan? commandTimeout)
    {
        try
        {
            var result = commandTimeout.HasValue
                ? await WindrosePlusTimeout.RunAsync(
                    innerCt => windrose.SendRconAsync(command, innerCt),
                    cancellationToken,
                    commandTimeout.Value)
                : await windrose.SendRconAsync(command, cancellationToken);
            if (!result.Success)
            {
                return (Array.Empty<WindrosePlayer>(), false);
            }

            var players = parser(result.Message);
            return (players, players.Count > 0 || LooksLikePlayerListResponse(command, result.Message));
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return (Array.Empty<WindrosePlayer>(), false);
        }
    }

    private static bool LooksLikePlayerListResponse(string command, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return string.Equals(command, "wrsm.players", StringComparison.OrdinalIgnoreCase)
            ? message.Contains("[WRSM]", StringComparison.OrdinalIgnoreCase) &&
              (message.Contains("players", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("no players online", StringComparison.OrdinalIgnoreCase))
            : message.Contains("No players online", StringComparison.OrdinalIgnoreCase) ||
              message.Contains("Online (", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseLine(string line, out WindrosePlayer player)
    {
        player = new WindrosePlayer("", false, 0, 0, 0);
        var dotIndex = line.IndexOf('.', StringComparison.Ordinal);
        if (dotIndex < 0 || dotIndex + 1 >= line.Length)
        {
            return false;
        }

        var payload = line[(dotIndex + 1)..].Trim();
        var atIndex = payload.LastIndexOf(" @ ", StringComparison.Ordinal);
        if (atIndex < 0)
        {
            return false;
        }

        var name = payload[..atIndex].Trim();
        var coordinates = payload[(atIndex + 3)..].Split(',', StringSplitOptions.TrimEntries);
        if (string.IsNullOrWhiteSpace(name) || coordinates.Length < 3 ||
            !TryParseDouble(coordinates[0], out var x) ||
            !TryParseDouble(coordinates[1], out var y) ||
            !TryParseDouble(coordinates[2], out var z))
        {
            return false;
        }

        player = new WindrosePlayer(name, true, x, y, z, name);
        return true;
    }

    private static bool TryParseWrsmLine(string line, out WindrosePlayer player)
    {
        player = new WindrosePlayer("", false, 0, 0, 0);
        var atIndex = line.LastIndexOf(" @ ", StringComparison.Ordinal);
        if (atIndex < 0)
        {
            return false;
        }

        var name = line[..atIndex].Trim();
        var coordinates = line[(atIndex + 3)..].Split(',', StringSplitOptions.TrimEntries);
        if (string.IsNullOrWhiteSpace(name) || coordinates.Length < 3 ||
            !TryParseDouble(coordinates[0], out var x) ||
            !TryParseDouble(coordinates[1], out var y) ||
            !TryParseDouble(coordinates[2], out var z))
        {
            return false;
        }

        player = new WindrosePlayer(name, true, x, y, z);
        return true;
    }

    private static WindrosePlayer WithDisplayName(WindrosePlayer display, WindrosePlayer live)
    {
        return new WindrosePlayer(
            display.Name,
            display.Alive,
            live.X,
            live.Y,
            live.Z,
            display.RconName ?? live.RconName ?? live.Name);
    }

    private static int FindLiveIndexByName(IReadOnlyList<WindrosePlayer> live, bool[] usedLive, string name)
    {
        for (var i = 0; i < live.Count; i++)
        {
            if (!usedLive[i] && (Matches(live[i].Name, name) || Matches(live[i].RconName, name)))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindNearestLiveIndex(IReadOnlyList<WindrosePlayer> live, bool[] usedLive, WindrosePlayer display)
    {
        var bestIndex = -1;
        var bestDistance = double.PositiveInfinity;
        for (var i = 0; i < live.Count; i++)
        {
            if (usedLive[i])
            {
                continue;
            }

            var dx = live[i].X - display.X;
            var dy = live[i].Y - display.Y;
            var distance = (dx * dx) + (dy * dy);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    private static bool Matches(string? left, string right)
    {
        return !string.IsNullOrWhiteSpace(left) &&
            string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseDouble(string value, out double result)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }

    private static bool IsReadFailure(Exception exception)
    {
        return exception is HttpRequestException or TaskCanceledException or TimeoutException or InvalidOperationException;
    }
}

public sealed record WindroseLivePlayerReadResult(IReadOnlyList<WindrosePlayer> Players, bool Available);
