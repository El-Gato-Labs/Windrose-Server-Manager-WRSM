using System.Globalization;

namespace WRSM.Server.WindrosePlus;

public static class CommandBuilder
{
    public static string BuildAnnouncementCommand(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return "wrsm.announce " + Quote(message);
    }

    public static string BuildSpeedCommand(string playerName, decimal multiplier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);
        if (multiplier < 0 || multiplier > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(multiplier), "Speed multiplier must be between 0 and 20.");
        }

        return "wp.speed " + Quote(playerName) + " " + multiplier.ToString("0.###", CultureInfo.InvariantCulture);
    }

    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Any(char.IsControl))
        {
            throw new ArgumentException("Command values cannot contain control characters.", nameof(value));
        }

        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
