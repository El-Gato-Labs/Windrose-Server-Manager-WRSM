namespace WRSM.Server.Operations;

// Wall-clock schedule arithmetic shared by the scheduled restart and the scheduled backups.
internal static class ScheduleClock
{
    // The wall-clock time something is due on a date. A time inside a spring-forward gap does not exist on that date; it
    // is then due at the first instant that does, which is where the gap ends.
    public static DateTime LocalTimeOn(DateOnly date, TimeZoneInfo timeZone, TimeSpan timeOfDay)
    {
        var local = date.ToDateTime(TimeOnly.FromTimeSpan(timeOfDay), DateTimeKind.Unspecified);
        if (!timeZone.IsInvalidTime(local))
        {
            return local;
        }

        // Gaps are whole minutes and never longer than a day.
        local = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified);
        for (var minutes = 0; minutes < 24 * 60 && timeZone.IsInvalidTime(local); minutes++)
        {
            local = local.AddMinutes(1);
        }

        return local;
    }

    // The instant a wall-clock time is. An ambiguous time (the repeated hour of a fall-back) is read as standard time.
    public static DateTimeOffset Instant(DateTime localTime, TimeZoneInfo timeZone)
    {
        return new DateTimeOffset(
            TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified), timeZone),
            TimeSpan.Zero);
    }
}
