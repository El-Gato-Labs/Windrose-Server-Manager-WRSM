using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;

namespace WRSM.Server.Operations;

// One SteamCMD at a time per SteamCMD folder. SteamCMD updates its own files when it starts, so two of them in one folder
// (an update check and a server update) can break the installation they share. A SteamCMD that survived being killed keeps
// its folder closed: later runs are refused until it has exited.
internal static class SteamCmdLock
{
    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

    public static async Task RunAsync(
        ProcessStartInfo startInfo,
        Action<string> log,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(startInfo.FileName, cancellationToken);
        await WindowsServerProcessManager.RunChildProcessAsync(
            startInfo,
            "SteamCMD",
            log,
            cancellationToken,
            timeout,
            onSurvivor: lease.KeepClosedUntilExit);
    }

    public static async Task<Lease> AcquireAsync(string steamCmdPath, CancellationToken cancellationToken)
    {
        var entry = EntryFor(steamCmdPath);
        await entry.Gate.WaitAsync(cancellationToken);
        if (entry.FindSurvivor() is { } processId)
        {
            entry.Gate.Release();
            throw new ChildProcessStillRunningException(SurvivorMessage(processId));
        }

        return new Lease(entry);
    }

    // For a caller that is about to stop the server for an update: refusing now leaves it running.
    public static void ThrowIfClosed(string steamCmdPath)
    {
        if (EntryFor(steamCmdPath).FindSurvivor() is { } processId)
        {
            throw new InvalidOperationException(SurvivorMessage(processId));
        }
    }

    private static string SurvivorMessage(int processId)
    {
        return $"An earlier SteamCMD could not be stopped and is still running (PID {processId}). End it in Task Manager and try again.";
    }

    private static Entry EntryFor(string steamCmdPath)
    {
        return Entries.GetOrAdd(Path.GetFullPath(steamCmdPath), _ => new Entry());
    }

    internal sealed class Lease : IDisposable
    {
        private readonly Entry _entry;
        private int _released;

        internal Lease(Entry entry)
        {
            _entry = entry;
        }

        // Takes over the process, which the caller must not dispose.
        public void KeepClosedUntilExit(Process process)
        {
            _entry.SetSurvivor(process);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _entry.Gate.Release();
            }
        }
    }

    internal sealed class Entry
    {
        private readonly object _sync = new();
        private Process? _survivor;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public void SetSurvivor(Process process)
        {
            lock (_sync)
            {
                _survivor = process;
            }
        }

        // The PID of the survivor while it is running, otherwise null.
        public int? FindSurvivor()
        {
            lock (_sync)
            {
                if (_survivor is null)
                {
                    return null;
                }

                try
                {
                    if (!_survivor.HasExited)
                    {
                        return _survivor.Id;
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Not known to be gone, so the folder stays closed.
                    return _survivor.Id;
                }

                _survivor.Dispose();
                _survivor = null;
                return null;
            }
        }
    }
}
