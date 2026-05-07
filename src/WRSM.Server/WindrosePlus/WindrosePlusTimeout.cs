using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

internal static class WindrosePlusTimeout
{
    private const int DefaultTimeoutSeconds = 6;
    private const int MinimumTimeoutSeconds = 1;
    private const int MaximumTimeoutSeconds = 60;

    public static TimeSpan ReadTimeout(WrsmConfig config)
    {
        return TimeSpan.FromSeconds(ClampedTimeoutSeconds(config.WindrosePlus.TimeoutSeconds));
    }

    public static TimeSpan OptionalReadTimeout(WrsmConfig config)
    {
        return TimeSpan.FromSeconds(Math.Min(2, ClampedTimeoutSeconds(config.WindrosePlus.TimeoutSeconds)));
    }

    public static TimeSpan CommandTimeout(WrsmConfig config)
    {
        return TimeSpan.FromSeconds(Math.Max(3, ClampedTimeoutSeconds(config.WindrosePlus.TimeoutSeconds)));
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
