namespace WRSM.Server.WindrosePlus;

internal static class WindroseMapPointMerger
{
    public static IReadOnlyList<WindroseMapPoint> Merge(params IReadOnlyList<WindroseMapPoint>?[] sources)
    {
        var merged = new List<WindroseMapPoint>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            if (source is null)
            {
                continue;
            }

            foreach (var point in source)
            {
                var key = PointKey(point);
                if (seen.Add(key))
                {
                    merged.Add(point);
                }
            }
        }

        return merged;
    }

    private static string PointKey(WindroseMapPoint point)
    {
        return string.Join(
            '|',
            point.Kind.Trim(),
            point.Name.Trim(),
            Math.Round(point.X, 1, MidpointRounding.AwayFromZero),
            Math.Round(point.Y, 1, MidpointRounding.AwayFromZero),
            Math.Round(point.Z, 1, MidpointRounding.AwayFromZero));
    }
}
