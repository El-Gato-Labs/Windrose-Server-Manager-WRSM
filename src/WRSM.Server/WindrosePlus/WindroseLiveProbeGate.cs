using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace WRSM.Server.WindrosePlus;

// What one HTTP look at WindrosePlus' live data found: the livemap answer, and the status roster when the livemap had
// no players (null when the status read failed or was not needed).
internal sealed record WindroseLiveProbe(
    WindroseLiveMap Map,
    bool MapAvailable,
    IReadOnlyList<WindrosePlayer>? StatusPlayers);

// Lets many map clients share one probe of the WindrosePlus dashboard: it is single-threaded, so every extra request
// competes with the game's own RCON traffic. One gate per client instance, so each WRSM app (and server) has its own.
internal sealed class WindroseLiveProbeGate
{
    private static readonly ConditionalWeakTable<IWindrosePlusClient, WindroseLiveProbeGate> Gates = new();

    private readonly object _gate = new();
    private Task<WindroseLiveProbe>? _current;
    private long _startedAt;

    public static WindroseLiveProbeGate For(IWindrosePlusClient windrose)
    {
        return Gates.GetValue(windrose, static _ => new WindroseLiveProbeGate());
    }

    // Starts a probe unless one is running or the last one started less than minInterval ago, in which case that probe's
    // result is shared.
    public Task<WindroseLiveProbe> GetAsync(TimeSpan minInterval, Func<Task<WindroseLiveProbe>> probe)
    {
        lock (_gate)
        {
            if (_current is not null &&
                (!_current.IsCompleted || Stopwatch.GetElapsedTime(_startedAt) < minInterval))
            {
                return _current;
            }

            _startedAt = Stopwatch.GetTimestamp();
            _current = probe();
            return _current;
        }
    }
}
