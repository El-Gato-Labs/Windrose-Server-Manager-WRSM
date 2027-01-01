using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

internal static class WindrosePlusTimeout
{
    private const int DefaultTimeoutSeconds = 6;
    private const int MinimumTimeoutSeconds = 1;
    private const int MaximumTimeoutSeconds = 60;

    // The game picks commands up every 6 seconds while nobody is online (every 2 otherwise), and the WindrosePlus
    // dashboard answers one request at a time, holding the line until the command is answered. A command that waits
    // behind one other therefore takes up to 12 seconds on a healthy, empty server.
    private const int MinimumCommandTimeoutSeconds = 15;

    // Long enough for one command on an empty server, and short enough to answer before the web UI gives up (10 s).
    private const int PageCommandTimeoutSeconds = 7;

    public static TimeSpan ReadTimeout(WrsmConfig config)
    {
        return TimeSpan.FromSeconds(ClampedTimeoutSeconds(config.WindrosePlus.TimeoutSeconds));
    }

    // For dashboard reads that only fill in details. Not for commands: see MinimumCommandTimeoutSeconds.
    public static TimeSpan OptionalReadTimeout(WrsmConfig config)
    {
        return TimeSpan.FromSeconds(Math.Min(2, ClampedTimeoutSeconds(config.WindrosePlus.TimeoutSeconds)));
    }

    public static TimeSpan CommandTimeout(WrsmConfig config)
    {
        return TimeSpan.FromSeconds(Math.Max(MinimumCommandTimeoutSeconds, ClampedTimeoutSeconds(config.WindrosePlus.TimeoutSeconds)));
    }

    // For a command whose answer a page is waiting for.
    public static TimeSpan PageCommandTimeout()
    {
        return TimeSpan.FromSeconds(PageCommandTimeoutSeconds);
    }

    public static async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await operation(timeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("WindrosePlus request timed out.", ex);
        }
    }

    private static int ClampedTimeoutSeconds(int value)
    {
        return Math.Clamp(value <= 0 ? DefaultTimeoutSeconds : value, MinimumTimeoutSeconds, MaximumTimeoutSeconds);
    }
}
