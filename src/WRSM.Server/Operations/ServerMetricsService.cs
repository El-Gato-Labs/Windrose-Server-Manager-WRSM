using System.Diagnostics;
using System.Runtime.InteropServices;
using WRSM.Server.Config;

namespace WRSM.Server.Operations;

public sealed class ServerMetricsService
{
    private readonly WrsmConfig _config;
    private readonly IServerProcessManager _processes;
    private readonly object _cpuLock = new();

    private DateTime _lastHostSampleUtc = DateTime.MinValue;
    private TimeSpan _lastHostCpuTotal = TimeSpan.Zero;
    private double _lastHostCpuPercent;
    private int _lastProcessId = -1;
    private DateTime _lastProcessSampleUtc = DateTime.MinValue;
    private TimeSpan _lastProcessCpuTotal = TimeSpan.Zero;
    private double _lastProcessCpuPercent;

    public ServerMetricsService(WrsmConfig config, IServerProcessManager processes)
    {
        _config = config;
        _processes = processes;
    }

    public async Task<ServerMetricsSnapshot> GetMetricsAsync(CancellationToken cancellationToken = default)
    {
        var hostCpu = SampleHostCpu();
        var (ramUsed, ramTotal) = GetHostRam();
        var (diskRoot, diskFree, diskTotal) = GetDiskInfo(_config.Operations.GameDirectory);
        var process = await GetProcessMetricsAsync(cancellationToken);

        var host = new HostMetricsSnapshot(
            CpuPercent: hostCpu,
            RamUsedBytes: ramUsed,
            RamTotalBytes: ramTotal,
            DiskFreeBytes: diskFree,
            DiskTotalBytes: diskTotal,
            DiskRoot: diskRoot);

        return new ServerMetricsSnapshot(host, process, DateTimeOffset.UtcNow);
    }

    private async Task<ProcessMetricsSnapshot?> GetProcessMetricsAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _processes.GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
        if (snapshot.ProcessId is null)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById(snapshot.ProcessId.Value);
            if (process.HasExited)
            {
                return null;
            }

            var cpu = SampleProcessCpu(process);
            TimeSpan? uptime = null;
            try
            {
                uptime = DateTime.UtcNow - process.StartTime.ToUniversalTime();
            }
            catch (Exception)
            {
                uptime = null;
            }

            return new ProcessMetricsSnapshot(
                ProcessId: process.Id,
                CpuPercent: cpu,
                RamBytes: process.WorkingSet64,
                UptimeSeconds: uptime is null ? null : (long)Math.Max(0, uptime.Value.TotalSeconds));
        }
        catch (Exception)
        {
            return null;
        }
    }

    private double SampleHostCpu()
    {
        lock (_cpuLock)
        {
            var now = DateTime.UtcNow;
            var total = TimeSpan.Zero;
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    total += process.TotalProcessorTime;
                }
                catch (Exception)
                {
                    // Some protected system processes cannot be inspected by a normal user.
                }
                finally
                {
                    process.Dispose();
                }
            }

            if (_lastHostSampleUtc != DateTime.MinValue)
            {
                var elapsed = (now - _lastHostSampleUtc).TotalMilliseconds;
                var cpuDelta = (total - _lastHostCpuTotal).TotalMilliseconds;
                if (elapsed > 0 && Environment.ProcessorCount > 0)
                {
                    _lastHostCpuPercent = Math.Clamp(
                        cpuDelta / (elapsed * Environment.ProcessorCount) * 100.0,
                        0,
                        100);
                }
            }

            _lastHostSampleUtc = now;
            _lastHostCpuTotal = total;
            return _lastHostCpuPercent;
        }
    }

    private double SampleProcessCpu(Process process)
    {
        lock (_cpuLock)
        {
            var now = DateTime.UtcNow;
            TimeSpan total;
            try
            {
                total = process.TotalProcessorTime;
            }
            catch (Exception)
            {
                return _lastProcessCpuPercent;
            }

            if (_lastProcessId == process.Id && _lastProcessSampleUtc != DateTime.MinValue)
            {
                var elapsed = (now - _lastProcessSampleUtc).TotalMilliseconds;
                var cpuDelta = (total - _lastProcessCpuTotal).TotalMilliseconds;
                if (elapsed > 0 && Environment.ProcessorCount > 0)
                {
                    _lastProcessCpuPercent = Math.Clamp(
                        cpuDelta / (elapsed * Environment.ProcessorCount) * 100.0,
                        0,
                        100);
                }
            }
            else
            {
                _lastProcessCpuPercent = 0;
            }

            _lastProcessId = process.Id;
            _lastProcessSampleUtc = now;
            _lastProcessCpuTotal = total;
            return _lastProcessCpuPercent;
        }
    }

    private static (long Used, long Total) GetHostRam()
    {
        if (!OperatingSystem.IsWindows())
        {
            return (0, 0);
        }

        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return (0, 0);
        }

        var total = (long)status.TotalPhys;
        var available = (long)status.AvailPhys;
        return (total - available, total);
    }

    private static (string Root, long Free, long Total) GetDiskInfo(string diskPath)
    {
        try
        {
            var root = !string.IsNullOrWhiteSpace(diskPath) && Directory.Exists(diskPath)
                ? Path.GetPathRoot(Path.GetFullPath(diskPath))
                : Path.GetPathRoot(Environment.CurrentDirectory);
            root ??= "C:\\";

            var drive = new DriveInfo(root);
            return drive.IsReady
                ? (root, drive.AvailableFreeSpace, drive.TotalSize)
                : (root, 0, 0);
        }
        catch (Exception)
        {
            return ("?", 0, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
}

public sealed record ServerMetricsSnapshot(
    HostMetricsSnapshot Host,
    ProcessMetricsSnapshot? Process,
    DateTimeOffset Timestamp);

public sealed record HostMetricsSnapshot(
    double CpuPercent,
    long RamUsedBytes,
    long RamTotalBytes,
    long DiskFreeBytes,
    long DiskTotalBytes,
    string DiskRoot);

public sealed record ProcessMetricsSnapshot(
    int ProcessId,
    double CpuPercent,
    long RamBytes,
    long? UptimeSeconds);
