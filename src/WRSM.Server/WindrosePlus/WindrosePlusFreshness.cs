namespace WRSM.Server.WindrosePlus;

// How old a WindrosePlus data file may be before it no longer says anything about the running server. WindrosePlus
// rewrites rcon_status.json every 5 seconds and server_status.json every 5 seconds (30 while idle), so two minutes of
// silence means the game or WindrosePlus is gone, whatever the file still claims.
public static class WindrosePlusFreshness
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    // A timestamp slightly ahead of this machine's clock is tolerated; a far-future one is not trusted.
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromSeconds(30);

    public static bool IsFresh(long? unixSeconds, DateTimeOffset now)
    {
        if (!unixSeconds.HasValue)
        {
            return false;
        }

        try
        {
            return IsFresh(DateTimeOffset.FromUnixTimeSeconds(unixSeconds.Value), now);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public static bool IsFresh(DateTimeOffset? timestamp, DateTimeOffset now)
    {
        if (!timestamp.HasValue)
        {
            return false;
        }

        var age = now - timestamp.Value;
        return age <= MaxAge && age >= -MaxClockSkew;
    }
}
