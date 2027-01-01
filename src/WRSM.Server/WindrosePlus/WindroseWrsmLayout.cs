using System.Globalization;

namespace WRSM.Server.WindrosePlus;

public static class WindroseWrsmLayout
{
    // Layouts WRSM obtained by asking the plugin over RCON; "wrsm-plugin" is reserved for files the plugin writes itself.
    public const string RconSourceName = "wrsm-rcon";

    public static async Task<WindroseMapLayout?> ReadAsync(
        IWindrosePlusClient windrose,
        CancellationToken cancellationToken,
        TimeSpan? commandTimeout = null)
    {
        try
        {
            var result = commandTimeout.HasValue
                ? await WindrosePlusTimeout.RunAsync(
                    innerCt => windrose.SendRconAsync("wrsm.layout", innerCt),
                    cancellationToken,
                    commandTimeout.Value)
                : await windrose.SendRconAsync("wrsm.layout", cancellationToken);
            return result.Success ? Parse(result.Message) : null;
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            return null;
        }
    }

    public static WindroseMapLayout Parse(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return Empty();
        }

        var landmasses = new List<WindroseMapLandmass>();
        foreach (var rawLine in message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Split('|', StringSplitOptions.TrimEntries);
            if (parts.Length < 6 ||
                !(parts[0].Equals("land", StringComparison.OrdinalIgnoreCase) ||
                  parts[0].Equals("cell", StringComparison.OrdinalIgnoreCase)) ||
                !TryParseDouble(parts[2], out var x) ||
                !TryParseDouble(parts[3], out var y) ||
                !TryParseDouble(parts[4], out var width) ||
                !TryParseDouble(parts[5], out var height))
            {
                continue;
            }

            if (!HasUsableWorldCoordinates(x, y) || width <= 0 || height <= 0)
            {
                continue;
            }

            var rotation = parts.Length >= 7 && TryParseDouble(parts[6], out var parsedRotation)
                ? parsedRotation
                : 0;
            var kind = parts.Length >= 8 && !string.IsNullOrWhiteSpace(parts[7])
                ? parts[7]
                : parts[0];
            var name = string.IsNullOrWhiteSpace(parts[1]) ? kind : parts[1];
            if (IsUnrealObjectPlaceholder(name))
            {
                continue;
            }

            landmasses.Add(new WindroseMapLandmass(name, kind, x, y, width, height, rotation));
        }

        return new WindroseMapLayout(RconSourceName, DateTimeOffset.UtcNow, landmasses);
    }

    private static WindroseMapLayout Empty()
    {
        return new WindroseMapLayout(RconSourceName, DateTimeOffset.UtcNow, Array.Empty<WindroseMapLandmass>());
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
