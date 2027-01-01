namespace WRSM.Server.WindrosePlus;

/// <summary>
/// How the Sea Chart tiles lay out the world. WindrosePlus 1.3.16+ writes <c>"orientation": "north-up"</c> into
/// map_coords.json (image right = world Y, image down = -world X); tiles from older builds carry no field and use the
/// legacy layout (image right = world X, image down = world Y). Unrecognised values are never guessed at.
/// </summary>
public static class WindroseMapOrientation
{
    public const string Legacy = "legacy";
    public const string NorthUp = "north-up";

    /// <summary>
    /// Resolves the raw manifest value. A missing value is legacy; an unrecognised value yields a null orientation and an
    /// error message so callers can report the map as unusable instead of drawing misplaced markers.
    /// </summary>
    public static string? Resolve(string? raw, out string? error)
    {
        error = null;
        if (raw is null)
        {
            return Legacy;
        }

        if (string.Equals(raw, Legacy, StringComparison.Ordinal))
        {
            return Legacy;
        }

        if (string.Equals(raw, NorthUp, StringComparison.Ordinal))
        {
            return NorthUp;
        }

        var shown = raw.Length > 64 ? raw[..64] + "..." : raw;
        error = $"Unsupported map orientation '{shown}'. WRSM understands '{Legacy}' and '{NorthUp}'; update WRSM or regenerate the map with a matching WindrosePlus version.";
        return null;
    }
}
