using System.Collections.Concurrent;

namespace WRSM.Server.Security;

public sealed class LoginRateLimiter
{
    private const int MaxFailures = 5;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, FailureWindow> _failures = new();
    private readonly TimeProvider _timeProvider;

    public LoginRateLimiter()
        : this(TimeProvider.System)
    {
    }

    public LoginRateLimiter(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    public bool IsLimited(string key)
    {
        var now = _timeProvider.GetUtcNow();
        return _failures.TryGetValue(key, out var window) &&
               now - window.FirstFailureAt <= Window &&
               window.Count >= MaxFailures;
    }

    public void RecordFailure(string key)
    {
        var now = _timeProvider.GetUtcNow();
        _failures.AddOrUpdate(
            key,
            _ => new FailureWindow(now, 1),
            (_, existing) =>
            {
                if (now - existing.FirstFailureAt > Window)
                {
                    return new FailureWindow(now, 1);
                }

                return existing with { Count = existing.Count + 1 };
            });
    }

    public void Reset(string key)
    {
        _failures.TryRemove(key, out _);
    }

    private sealed record FailureWindow(DateTimeOffset FirstFailureAt, int Count);
}
