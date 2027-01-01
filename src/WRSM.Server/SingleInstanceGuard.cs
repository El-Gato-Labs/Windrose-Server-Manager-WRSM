using System.Security.Cryptography;
using System.Text;

namespace WRSM.Server;

// Keeps a second WRSM from running on the PC at the same time: two instances would both supervise, back up and restart
// the same game server, and a second launch of the same folder would run its startup recovery against a live install
// before it even failed to bind its port. The guard is a named mutex. Mutex ownership belongs to a thread, so the
// guard must be acquired and disposed on the same thread (Program.Main).
internal sealed class SingleInstanceGuard : IDisposable
{
    private const string BaseName = "WRSM.Server.SingleInstance";

    private Mutex? _mutex;

    private SingleInstanceGuard(Mutex mutex)
    {
        _mutex = mutex;
    }

    // One instance per PC. A developer who points WRSM_CONFIG at a separate configuration gets a guard of its own for
    // that file, so it can run beside the installed WRSM but never twice on the same file.
    public static string MutexName(string? configPathOverride)
    {
        if (string.IsNullOrWhiteSpace(configPathOverride))
        {
            return BaseName;
        }

        var fullPath = Path.GetFullPath(configPathOverride.Trim()).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)), 0, 16);
        return $"{BaseName}.{hash}";
    }

    public static string AlreadyRunningMessage(string? configPathOverride)
    {
        return string.IsNullOrWhiteSpace(configPathOverride)
            ? "WRSM is already running on this PC. Only one WRSM may run at a time; close the other one before starting it again."
            : $"WRSM is already running with the configuration {Path.GetFullPath(configPathOverride.Trim())}. " +
              "Close that instance before starting it again.";
    }

    // The guard when this process is the only instance, otherwise null. The mutex lives in the Global namespace so it
    // holds across sessions (a service and an interactive login); where that namespace is refused, the session's own is
    // used instead.
    public static SingleInstanceGuard? TryAcquire(string name)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, @"Global\" + name);
        }
        catch (UnauthorizedAccessException)
        {
            mutex = new Mutex(initiallyOwned: false, @"Local\" + name);
        }

        bool acquired;
        try
        {
            acquired = mutex.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // The previous owner exited without releasing it (it crashed or was killed): the mutex is now this process's.
            acquired = true;
        }

        if (!acquired)
        {
            mutex.Dispose();
            return null;
        }

        return new SingleInstanceGuard(mutex);
    }

    public void Dispose()
    {
        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is null)
        {
            return;
        }

        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // Not owned by this thread; closing the handle below still lets the next instance take it (as abandoned).
        }

        mutex.Dispose();
    }
}
