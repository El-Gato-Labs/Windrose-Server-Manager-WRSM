using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Operations;

public sealed class WindowsServerProcessManager : IServerProcessManager
{
    public const string UnreadableGameProcessDetail = "A Windrose server process is running whose location could not be read.";

    // The dashboard state is Unknown with this detail when something may be serving the dashboard that this manager
    // cannot attribute to the install or stop. Callers that need a confirmed stop compare against it.
    internal static string DashboardPortInUseDetail(string endpoint)
    {
        return $"The dashboard port {endpoint} is in use by a process that is not this install's WindrosePlus dashboard.";
    }

    public const string UnreadableDashboardProcessDetail = "A WindrosePlus dashboard may be running but its process could not be inspected.";

    private const int MinStopTimeoutSeconds = 10;
    private const int MaxStopTimeoutSeconds = 600;
    private static readonly HashSet<string> GenericProcessHostNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd",
        "conhost",
        "dotnet",
        "powershell",
        "pwsh",
        "sh",
        "wscript",
        "cscript",
        "windowsterminal",
        "wt"
    };

    // A launcher shell (cmd host) that outlives its game gets this long to exit by itself before it is removed.
    private static readonly TimeSpan LauncherHostSettleTimeout = TimeSpan.FromSeconds(5);

    // The WindrosePlus dashboard keeps no state that a graceful exit would save, so it gets a short grace period
    // after the Ctrl+C before it is terminated.
    internal static readonly TimeSpan DashboardStopTimeout = TimeSpan.FromSeconds(10);

    // The dashboard is a PowerShell script (windrose_plus_server.ps1), so its process is a System32 script host. It
    // is attributed to an install by the script on its command line, not by where its executable lives.
    private const string DashboardScriptFileName = "windrose_plus_server.ps1";
    private static readonly string[] DashboardScriptHostNames = ["powershell", "pwsh"];

    // How long a dashboard port probe may take. The dashboard listens on loopback, so a longer wait only means
    // that nothing is there.
    private static readonly TimeSpan DashboardProbeTimeout = TimeSpan.FromMilliseconds(500);

    // A game that dies on start (a bad config, a missing file, a port in use) usually does so within seconds, so a start
    // is only reported once the game process is still there after this delay. A launcher that is still running when the
    // delay ends (a .bat or a wrapper that starts the game itself) gets up to GameStartConfirmTimeout longer for the game
    // process to appear.
    internal static readonly TimeSpan GameStartSettleDelay = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan GameStartConfirmTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GameStartPollInterval = TimeSpan.FromMilliseconds(500);

    // How long to wait for a killed process (and its tree) to disappear before it is reported as still running.
    private static readonly TimeSpan ChildKillTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PostKillWaitTimeout = TimeSpan.FromSeconds(30);

    // A SteamCMD update or validation of a whole game install can take a long time on a slow link, but one that has run
    // for this long is hung. The limits keep a hung child from holding the server operation slot forever.
    internal static readonly TimeSpan SteamCmdTimeout = TimeSpan.FromMinutes(60);
    internal static readonly TimeSpan ConfigBuildTimeout = TimeSpan.FromMinutes(10);

    private readonly WrsmConfig _config;
    private readonly IConsoleCtrlSignal _consoleCtrl;
    private readonly Func<Process, bool> _closeMainWindow;
    private readonly Func<Process, string?> _readImagePath;
    private readonly Func<Process, string?> _readCommandLine;
    private readonly TimeSpan _dashboardStopTimeout;
    private readonly Func<string, int, CancellationToken, Task<bool>> _canConnect;
    private readonly Func<ProcessStartInfo, Process?> _startProcess;
    private readonly TimeSpan _gameStartSettleDelay;
    private readonly TimeSpan _gameStartConfirmTimeout;

    public WindowsServerProcessManager(WrsmConfig config)
        : this(config, new ConsoleCtrlSignal())
    {
    }

    internal WindowsServerProcessManager(
        WrsmConfig config,
        IConsoleCtrlSignal consoleCtrl,
        WindowsServerProcessManagerHooks? hooks = null)
    {
        _config = config;
        _consoleCtrl = consoleCtrl;
        _closeMainWindow = hooks?.CloseMainWindow ?? TryCloseMainWindow;
        _readImagePath = hooks?.ReadImagePath ?? ProcessImagePath.TryGet;
        _readCommandLine = hooks?.ReadCommandLine ?? ProcessCommandLine.TryGet;
        _dashboardStopTimeout = hooks?.DashboardStopTimeout ?? DashboardStopTimeout;
        _canConnect = hooks?.CanConnect ?? CanConnectToLoopbackAsync;
        _startProcess = hooks?.StartProcess ?? Process.Start;
        _gameStartSettleDelay = hooks?.GameStartSettleDelay ?? GameStartSettleDelay;
        _gameStartConfirmTimeout = hooks?.GameStartConfirmTimeout ?? GameStartConfirmTimeout;
    }

    public async Task<ManagedProcessSnapshot> GetProcessAsync(
        ManagedProcessKind kind,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var processNames = GetProcessNames(kind);
        if (processNames.Count == 0 && !HasBuiltInDetection(kind))
        {
            return new ManagedProcessSnapshot(
                kind,
                ManagedProcessState.Unknown,
                null,
                kind == ManagedProcessKind.WindrosePlusDashboard
                    ? "No WindrosePlus install location or process names configured"
                    : "No process names configured");
        }

        // Only processes that run from this install count. A same-named process from another install (or any
        // other Windrose server on the PC) must never make this server look Running.
        using var scan = ScanProcesses(kind);
        var owned = scan.Owned.FirstOrDefault();
        if (owned is not null)
        {
            return new ManagedProcessSnapshot(
                kind,
                ManagedProcessState.Running,
                owned.Id,
                owned.ProcessName);
        }

        // A server process whose image path cannot be read may well be this install's (for example started under
        // another account). Reporting Stopped would let every guard that waits for "stopped" proceed while the
        // world is in use, so the state is unknown until the process goes away. A readable path elsewhere is a
        // different install and still counts as not running.
        if (scan.Foreign.Any(foreign => string.IsNullOrWhiteSpace(foreign.ExecutablePath)))
        {
            return new ManagedProcessSnapshot(
                kind,
                ManagedProcessState.Unknown,
                null,
                UnreadableGameProcessDetail);
        }

        // The same holds for the dashboard when its port answers while no process of this install explains it. If a
        // script host's command line could not be read, that process may be this install's dashboard under another
        // account, so it is not reported Stopped: a stop must not claim success while it keeps serving. If every script
        // host could be read and none is this install's, something else holds the port (another install's dashboard).
        if (kind == ManagedProcessKind.WindrosePlusDashboard &&
            await IsDashboardListeningAsync(cancellationToken) is { } endpoint)
        {
            return scan.UnreadableScriptHostCount > 0
                ? new ManagedProcessSnapshot(kind, ManagedProcessState.Unknown, null, UnreadableDashboardProcessDetail)
                : new ManagedProcessSnapshot(kind, ManagedProcessState.Stopped, null, DashboardPortInUseDetail(endpoint));
        }

        return new ManagedProcessSnapshot(
            kind,
            ManagedProcessState.Stopped,
            null,
            "No matching process");
    }

    public Task<IReadOnlyList<ForeignProcessInfo>> FindForeignGameProcessesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var scan = ScanProcesses(ManagedProcessKind.Game);
        return Task.FromResult(scan.Foreign);
    }

    public async Task StartAsync(
        ManagedProcessKind kind,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var launcherPath = GetLauncherPath(kind);
        if (string.IsNullOrWhiteSpace(launcherPath))
        {
            throw new InvalidOperationException(
                $"Server process manager is not configured: {kind} launcher path is not configured.");
        }

        if (!File.Exists(launcherPath))
        {
            throw new FileNotFoundException($"{kind} launcher path does not exist.", launcherPath);
        }

        if (kind == ManagedProcessKind.Game)
        {
            ThrowIfAnyGameServerIsRunning();
            await StartGameAsync(launcherPath, log, cancellationToken);
            return;
        }

        // The dashboard outlives a game restart, so starting it again must not run a second instance.
        var unreadableScriptHosts = 0;
        using (var scan = ScanProcesses(kind))
        {
            var running = scan.Owned.FirstOrDefault();
            if (running is not null)
            {
                log($"{kind} is already running (PID {running.Id}); not starting another instance.");
                return;
            }

            unreadableScriptHosts = scan.UnreadableScriptHostCount;
        }

        // Whatever answers on the dashboard port blocks a second launch, which could not bind it anyway. A listener
        // that no readable process of this install explains is reported as it is reported by the state probe.
        if (await IsDashboardListeningAsync(cancellationToken) is { } endpoint)
        {
            log(unreadableScriptHosts > 0
                ? $"{kind} not started: something is listening on {endpoint} and its process could not be inspected."
                : $"{kind} not started. {DashboardPortInUseDetail(endpoint)}");
            return;
        }

        var startInfo = CreateLauncherStartInfo(kind, launcherPath);
        ConsoleNative.AllowCtrlCForChildProcesses();
        _startProcess(startInfo)?.Dispose();
        log($"Started {kind} using {launcherPath}.");
    }

    // The loopback endpoint the WindrosePlus dashboard answers on, when something is listening there; otherwise
    // null. A dashboard on another machine (or no valid address) cannot be probed and never counts as running.
    private async Task<string?> IsDashboardListeningAsync(CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(_config.WindrosePlus.BaseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps) ||
            !baseUri.IsLoopback ||
            baseUri.Port <= 0)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DashboardProbeTimeout);
        try
        {
            return await _canConnect(baseUri.DnsSafeHost, baseUri.Port, timeout.Token)
                ? $"{baseUri.DnsSafeHost}:{baseUri.Port}"
                : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<bool> CanConnectToLoopbackAsync(string host, int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, cancellationToken);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private void ThrowIfAnyGameServerIsRunning()
    {
        using var scan = ScanProcesses(ManagedProcessKind.Game);
        var owned = scan.Owned.FirstOrDefault();
        if (owned is not null)
        {
            throw new InvalidOperationException(StartGuardMessages.AlreadyRunning(owned.Id));
        }

        var foreign = scan.Foreign.FirstOrDefault();
        if (foreign is not null)
        {
            throw new InvalidOperationException(StartGuardMessages.ForeignServerRunning(foreign));
        }
    }

    private async Task StartGameAsync(
        string launcherPath,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var target = ResolveGameLaunchTarget(launcherPath, _config.Operations.GameDirectory);
        await BuildWindrosePlusConfigAsync(target.InstallDirectory, log, cancellationToken);

        var startInfo = CreateGameServerStartInfo(target.ExecutablePath, target.InstallDirectory);
        ConsoleNative.AllowCtrlCForChildProcesses();
        using var launched = _startProcess(startInfo);
        log($"Started Game using {target.ExecutablePath}.");
        await ConfirmGameStartedAsync(launched, log, cancellationToken);
    }

    // The game is judged by the process scan, never by the launched handle: a .bat or wrapper launcher is not the game
    // process. A game that is gone once the start has settled crashed on start, and the start fails so it is not
    // reported as running. An Unknown state is not a failure: a server process is there, it only cannot be attributed.
    private async Task ConfirmGameStartedAsync(Process? launched, Action<string> log, CancellationToken cancellationToken)
    {
        await Task.Delay(_gameStartSettleDelay, cancellationToken);
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            var game = await GetProcessAsync(ManagedProcessKind.Game, cancellationToken);
            if (game.State == ManagedProcessState.Running)
            {
                log($"Game server is running (PID {game.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}).");
                return;
            }

            if (game.State != ManagedProcessState.Stopped)
            {
                log($"Game server was started, but its process could not be confirmed: {game.Detail ?? "unknown state"}.");
                return;
            }

            var launcherAlive = launched is not null && !TryHasExited(launched);
            if (launcherAlive && waiting.Elapsed < _gameStartConfirmTimeout)
            {
                await Task.Delay(GameStartPollInterval, cancellationToken);
                continue;
            }

            throw new InvalidOperationException(launcherAlive
                ? $"The game server process did not appear within {FormatDuration(_gameStartSettleDelay + _gameStartConfirmTimeout)} " +
                  "of the launch. Check the configured game process names and the server log."
                : $"The game server exited within {FormatDuration(TimeSpan.FromSeconds(Math.Ceiling((_gameStartSettleDelay + waiting.Elapsed).TotalSeconds)))} of starting. " +
                  "Check the server log for the cause.");
        }
    }

    internal static ProcessStartInfo CreateLauncherStartInfo(ManagedProcessKind kind, string launcherPath)
    {
        if (IsCommandScript(launcherPath))
        {
            return CreateHiddenCommandScriptStartInfo(
                launcherPath,
                Path.GetDirectoryName(launcherPath) ?? AppContext.BaseDirectory);
        }

        return new ProcessStartInfo
        {
            FileName = launcherPath,
            WorkingDirectory = Path.GetDirectoryName(launcherPath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
    }

    internal static ProcessStartInfo CreateGameServerStartInfo(string executablePath, string installDirectory)
    {
        var workingDirectory = string.IsNullOrWhiteSpace(installDirectory)
            ? Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory
            : installDirectory;
        if (IsCommandScript(executablePath))
        {
            return CreateHiddenCommandScriptStartInfo(executablePath, workingDirectory);
        }

        var isShippingServer = Path.GetFileName(executablePath)
            .Equals("WindroseServer-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase);
        return new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments = isShippingServer ? "R5 -log" : "",
            WorkingDirectory = workingDirectory,
            UseShellExecute = true,
            CreateNoWindow = false,
            WindowStyle = ProcessWindowStyle.Normal
        };
    }

    private static ProcessStartInfo CreateHiddenCommandScriptStartInfo(string scriptPath, string workingDirectory)
    {
        var commandProcessor = Environment.GetEnvironmentVariable("COMSPEC");
        return new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(commandProcessor) ? "cmd.exe" : commandProcessor,
            Arguments = $"/d /s /c \"\"{scriptPath}\"\"",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
    }

    private static bool IsCommandScript(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase);
    }

    internal static GameLaunchTarget ResolveGameLaunchTarget(string launcherPath, string? configuredGameDirectory = null)
    {
        var installDirectory = ResolveGameInstallDirectory(launcherPath, configuredGameDirectory);
        if (!string.IsNullOrWhiteSpace(installDirectory))
        {
            var shippingExecutable = Path.Combine(
                installDirectory,
                "R5",
                "Binaries",
                "Win64",
                "WindroseServer-Win64-Shipping.exe");
            if (File.Exists(shippingExecutable))
            {
                return new GameLaunchTarget(shippingExecutable, installDirectory);
            }
        }

        return new GameLaunchTarget(
            launcherPath,
            string.IsNullOrWhiteSpace(installDirectory)
                ? Path.GetDirectoryName(launcherPath) ?? AppContext.BaseDirectory
                : installDirectory);
    }

    public async Task StopAsync(
        ManagedProcessKind kind,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        // Stop acts only on processes that run from this install; another server on the PC is never touched.
        using var scan = ScanProcesses(kind);
        if (scan.Owned.Count == 0)
        {
            throw new InvalidOperationException($"No running {kind} process was found for this install.");
        }

        var gracePeriod = kind == ManagedProcessKind.WindrosePlusDashboard
            ? _dashboardStopTimeout
            : TimeSpan.FromSeconds(ClampStopTimeoutSeconds(_config.Operations.StopTimeoutSeconds));
        var processes = scan.Owned.Where(process => !scan.LauncherHostIds.Contains(process.Id)).ToList();
        var launcherHosts = scan.Owned.Where(process => scan.LauncherHostIds.Contains(process.Id)).ToList();
        await StopProcessesAsync(kind, processes, launcherHosts, gracePeriod, log, cancellationToken);
    }

    internal static int ClampStopTimeoutSeconds(int configuredSeconds)
    {
        return Math.Clamp(configuredSeconds, MinStopTimeoutSeconds, MaxStopTimeoutSeconds);
    }

    public async Task RunSteamUpdateAsync(
        bool validate,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        var steamCmdPath = _config.Operations.SteamCmdPath;
        var gameDirectory = _config.Operations.GameDirectory;
        if (string.IsNullOrWhiteSpace(steamCmdPath))
        {
            throw new InvalidOperationException("SteamCMD path is not configured.");
        }

        if (!LocalPathPolicy.IsLocalSteamCmdPath(steamCmdPath))
        {
            throw new InvalidOperationException("SteamCMD path must be a local steamcmd.exe path.");
        }

        if (!File.Exists(steamCmdPath))
        {
            throw new FileNotFoundException("SteamCMD path does not exist.", steamCmdPath);
        }

        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            throw new InvalidOperationException("Game directory is not configured.");
        }

        if (!Directory.Exists(gameDirectory))
        {
            throw new DirectoryNotFoundException($"Game directory does not exist: {gameDirectory}");
        }

        var arguments =
            $"+@sSteamCmdForcePlatformType windows +force_install_dir \"{gameDirectory}\" " +
            $"+login anonymous +app_update {_config.Operations.SteamAppId}" +
            (validate ? " validate" : "") +
            " +quit";
        var startInfo = new ProcessStartInfo
        {
            FileName = steamCmdPath,
            Arguments = arguments,
            WorkingDirectory = Path.GetDirectoryName(steamCmdPath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        log($"Running SteamCMD update for app {_config.Operations.SteamAppId}.");
        await SteamCmdLock.RunAsync(startInfo, log, SteamCmdTimeout, cancellationToken);
    }

    // Runs a child process to completion and streams its output to log. A child that is abandoned before it
    // finishes (the operation was cancelled, it ran past the timeout, or reading its output failed) is killed
    // together with everything it started, so an abandoned SteamCMD update or config build never keeps writing to
    // the install after the operation lock has been released. The timeout bounds how long a hung child can hold the
    // operation slot; it goes through the same kill-tree path as a cancelled child. A null timeout waits for the child
    // without bound. A child that is still alive after the kill is handed to onSurvivor, which then owns the process.
    internal static async Task RunChildProcessAsync(
        ProcessStartInfo startInfo,
        string description,
        Action<string> log,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        TimeSpan? killTimeout = null,
        Action<Process>? onSurvivor = null)
    {
        var process = new Process { StartInfo = startInfo };
        var handedOver = false;
        try
        {
            await RunChildProcessAsync(process, description, log, cancellationToken, timeout, killTimeout, () =>
            {
                handedOver = onSurvivor is not null;
                onSurvivor?.Invoke(process);
            });
        }
        finally
        {
            if (!handedOver)
            {
                process.Dispose();
            }
        }
    }

    private static async Task RunChildProcessAsync(
        Process process,
        string description,
        Action<string> log,
        CancellationToken cancellationToken,
        TimeSpan? timeout,
        TimeSpan? killTimeout,
        Action onSurvived)
    {
        process.OutputDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
            {
                log(args.Data);
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
            {
                log(args.Data);
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException($"{description} failed to start.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit)
        {
            deadline.CancelAfter(limit);
        }

        var processId = process.Id;
        var killWait = killTimeout ?? ChildKillTimeout;
        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (timeout is { } expired && deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            var stopped = await KillProcessTreeAsync(process, description, log, killWait);
            if (!stopped)
            {
                onSurvived();
            }

            throw stopped
                ? new InvalidOperationException($"{description} did not finish within {FormatDuration(expired)} and was stopped.")
                : new ChildProcessStillRunningException(
                    $"{description} did not finish within {FormatDuration(expired)} and could not be stopped (PID {processId} is still running).");
        }
        catch
        {
            if (!await KillProcessTreeAsync(process, description, log, killWait))
            {
                onSurvived();
            }

            throw;
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{description} exited with code {process.ExitCode}.");
        }
    }

    internal static string FormatDuration(TimeSpan duration)
    {
        if (duration >= TimeSpan.FromMinutes(1) && duration.Ticks % TimeSpan.TicksPerMinute == 0)
        {
            var minutes = (long)duration.TotalMinutes;
            return minutes == 1 ? "1 minute" : $"{minutes} minutes";
        }

        if (duration.Ticks % TimeSpan.TicksPerSecond == 0)
        {
            var seconds = (long)duration.TotalSeconds;
            return seconds == 1 ? "1 second" : $"{seconds} seconds";
        }

        return $"{(long)duration.TotalMilliseconds} ms";
    }

    // Kills the process and everything it started, then waits (bounded) for it to be gone. Returns whether it is. This
    // is cleanup on the way out of an operation that already has its own outcome, so it is never cancelled by the
    // caller's token and never throws: the original error must reach the admin, not an error from the cleanup.
    private static async Task<bool> KillProcessTreeAsync(
        Process process,
        string description,
        Action<string> log,
        TimeSpan waitTimeout)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It exited on its own, or part of the tree could not be reached; the wait below shows which.
        }
        catch (AggregateException ex)
        {
            // Kill(entireProcessTree: true) collects what it could not kill. The process itself may be gone anyway.
            TryLog(log, $"{description}: not every process in its tree could be terminated: {Describe(ex)}");
        }

        try
        {
            using var timeout = new CancellationTokenSource(waitTimeout);
            await process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            var exited = TryHasExited(process);
            if (!exited)
            {
                TryLog(log, $"{description} did not exit within {FormatDuration(waitTimeout)} after it was killed.");
            }

            return exited;
        }
    }

    private static string Describe(AggregateException exception)
    {
        return string.Join("; ", exception.Flatten().InnerExceptions.Select(inner => inner.Message));
    }

    // A log sink that throws must not turn cleanup into a second failure.
    private static void TryLog(Action<string> log, string message)
    {
        try
        {
            log(message);
        }
        catch (Exception)
        {
            // Nothing else to tell.
        }
    }

    // Splits every live process that matches the configured names into processes that run from this install
    // (Owned) and processes that do not (Foreign). A process whose image path cannot be read is never owned.
    // Launcher host windows are matched by their launcher-specific hashed title and are always owned.
    private ProcessScan ScanProcesses(ManagedProcessKind kind)
    {
        var owned = new List<Process>();
        var foreign = new List<ForeignProcessInfo>();
        var launcherHostIds = new HashSet<int>();
        var unreadableScriptHosts = 0;
        var ownedRoots = GetOwnedDirectories(kind);
        try
        {
            foreach (var process in FindConfiguredProcesses(GetProcessNames(kind)))
            {
                if (owned.Any(existing => existing.Id == process.Id) || !IsAlive(process))
                {
                    process.Dispose();
                    continue;
                }

                var executablePath = _readImagePath(process);
                if (ProcessPathScope.IsInsideAny(executablePath, ownedRoots))
                {
                    owned.Add(process);
                    continue;
                }

                if (kind == ManagedProcessKind.Game)
                {
                    foreign.Add(new ForeignProcessInfo(process.Id, executablePath));
                }

                process.Dispose();
            }

            if (kind == ManagedProcessKind.WindrosePlusDashboard)
            {
                var scripts = GetDashboardScriptPaths();
                if (scripts.Count > 0)
                {
                    foreach (var process in FindConfiguredProcesses(DashboardScriptHostNames))
                    {
                        if (owned.Any(existing => existing.Id == process.Id) || !IsAlive(process))
                        {
                            process.Dispose();
                            continue;
                        }

                        var commandLine = _readCommandLine(process);
                        if (CommandLinePathMatcher.RunsPowerShellScript(commandLine, scripts))
                        {
                            owned.Add(process);
                            continue;
                        }

                        // A command line that could not be read from a process that is still there says nothing
                        // about whether it is the dashboard. (One that ended meanwhile is simply gone.)
                        if (string.IsNullOrWhiteSpace(commandLine) && !TryHasExited(process))
                        {
                            unreadableScriptHosts++;
                        }

                        process.Dispose();
                    }
                }
            }

            foreach (var host in FindLauncherHostProcesses(kind))
            {
                if (owned.Any(existing => existing.Id == host.Id))
                {
                    host.Dispose();
                    continue;
                }

                owned.Add(host);
                launcherHostIds.Add(host.Id);
            }
        }
        catch
        {
            foreach (var process in owned)
            {
                process.Dispose();
            }

            throw;
        }

        return new ProcessScan(owned, foreign, launcherHostIds, unreadableScriptHosts);
    }

    // Directories whose executables belong to this server. The game's install directory is authoritative;
    // legacy configs without one fall back to the directory derived from the launcher path. The OS reports a
    // process image by its final path, so a junction or symlink in the configured path adds its resolved target.
    private IReadOnlyList<string> GetOwnedDirectories(ManagedProcessKind kind)
    {
        var directories = new List<string>();
        if (!string.IsNullOrWhiteSpace(_config.Operations.GameDirectory))
        {
            directories.Add(_config.Operations.GameDirectory);
        }
        else if (!string.IsNullOrWhiteSpace(_config.Operations.GameLauncher))
        {
            directories.Add(ResolveGameInstallDirectory(_config.Operations.GameLauncher, null));
        }

        if (kind == ManagedProcessKind.WindrosePlusDashboard &&
            !string.IsNullOrWhiteSpace(_config.Operations.WindrosePlusLauncher))
        {
            var dashboardDirectory = Path.GetDirectoryName(_config.Operations.WindrosePlusLauncher);
            if (!string.IsNullOrWhiteSpace(dashboardDirectory))
            {
                directories.Add(dashboardDirectory);
            }
        }

        return ProcessPathScope.WithResolvedPaths(directories);
    }

    private static bool IsAlive(Process process)
    {
        // A process that cannot be queried was just enumerated, so it exists; treat it as alive so that an
        // unreadable foreign server still blocks a second start instead of being ignored.
        return !TryIsProcessRunning(process, out var running) || running;
    }

    private static IEnumerable<Process> FindConfiguredProcesses(IReadOnlyList<string> processNames)
    {
        foreach (var processName in processNames)
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                yield return process;
            }
        }
    }

    private IReadOnlyList<string> GetProcessNames(ManagedProcessKind kind)
    {
        var names = kind switch
        {
            ManagedProcessKind.Game => _config.Operations.GameProcessNames,
            ManagedProcessKind.WindrosePlusDashboard => _config.Operations.WindrosePlusProcessNames,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        return names
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => Path.GetFileNameWithoutExtension(name.Trim()))
            .Where(name => !GenericProcessHostNames.Contains(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private string GetLauncherPath(ManagedProcessKind kind)
    {
        return kind switch
        {
            ManagedProcessKind.Game => _config.Operations.GameLauncher,
            ManagedProcessKind.WindrosePlusDashboard => _config.Operations.WindrosePlusLauncher,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
    }

    // Dashboard detection needs no configuration: it only needs to know where the install is.
    private bool HasBuiltInDetection(ManagedProcessKind kind)
    {
        return kind == ManagedProcessKind.WindrosePlusDashboard && GetDashboardScriptPaths().Count > 0;
    }

    // The script spellings an owned install's dashboard can be started with: the WindrosePlus layout under the game
    // directory, and the launcher's own folder (windrose_plus\start_dashboard.bat runs server\windrose_plus_server.ps1;
    // a launcher inside server\ runs the script beside it). Junctions add the resolved spelling.
    private IReadOnlyList<string> GetDashboardScriptPaths()
    {
        var scripts = new List<string>();
        var gameDirectories = new List<string>();
        if (!string.IsNullOrWhiteSpace(_config.Operations.GameDirectory))
        {
            gameDirectories.Add(_config.Operations.GameDirectory);
        }
        else if (!string.IsNullOrWhiteSpace(_config.Operations.GameLauncher))
        {
            gameDirectories.Add(ResolveGameInstallDirectory(_config.Operations.GameLauncher, null));
        }

        foreach (var directory in ProcessPathScope.WithResolvedPaths(
            gameDirectories.Select(directory => Path.Combine(directory, "windrose_plus", "server"))))
        {
            scripts.Add(Path.Combine(directory, DashboardScriptFileName));
        }

        var launcherDirectory = string.IsNullOrWhiteSpace(_config.Operations.WindrosePlusLauncher)
            ? null
            : Path.GetDirectoryName(_config.Operations.WindrosePlusLauncher);
        if (!string.IsNullOrWhiteSpace(launcherDirectory))
        {
            foreach (var directory in ProcessPathScope.WithResolvedPaths(
                [launcherDirectory, Path.Combine(launcherDirectory, "server")]))
            {
                scripts.Add(Path.Combine(directory, DashboardScriptFileName));
            }
        }

        return scripts.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // The launcher path itself plus its spelling behind a junction.
    private IReadOnlyList<string> GetDashboardLauncherPaths()
    {
        var launcherPath = _config.Operations.WindrosePlusLauncher;
        var directory = string.IsNullOrWhiteSpace(launcherPath) ? null : Path.GetDirectoryName(launcherPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return [];
        }

        var fileName = Path.GetFileName(launcherPath);
        return ProcessPathScope.WithResolvedPaths([directory])
            .Select(resolved => Path.Combine(resolved, fileName))
            .ToArray();
    }

    private IEnumerable<Process> FindLauncherHostProcesses(ManagedProcessKind kind)
    {
        if (kind == ManagedProcessKind.WindrosePlusDashboard)
        {
            // The cmd shell that runs the dashboard launcher only exists to run it. It carries the launcher on its
            // command line (cmd /c "...\start_dashboard.bat") and has no window title of its own to match.
            var launchers = GetDashboardLauncherPaths();
            if (launchers.Count == 0)
            {
                yield break;
            }

            foreach (var process in FindConfiguredProcesses(["cmd"]))
            {
                if (IsAlive(process) && CommandLinePathMatcher.RunsCmdScript(_readCommandLine(process), launchers))
                {
                    yield return process;
                }
                else
                {
                    process.Dispose();
                }
            }

            yield break;
        }

        if (kind != ManagedProcessKind.Game)
        {
            yield break;
        }

        var launcherPath = GetLauncherPath(kind);
        if (string.IsNullOrWhiteSpace(launcherPath))
        {
            yield break;
        }

        // The hash in the title identifies this launcher path. Matching only the folder-name part would claim
        // another install's launcher window that happens to share the folder name.
        var title = CreateLauncherWindowTitle(kind, launcherPath);
        foreach (var process in FindConfiguredProcesses(["cmd"]))
        {
            if (!TryIsProcessRunning(process, out var running) || !running)
            {
                process.Dispose();
                continue;
            }

            if (TryReadMainWindowTitle(process, out var windowTitle) && MatchesLauncherWindowTitle(windowTitle, title))
            {
                yield return process;
            }
            else
            {
                process.Dispose();
            }
        }
    }

    // True only for the full title of this launcher path, hash included. The folder-name prefix alone is shared
    // by every install in a folder of that name, so it never identifies the launcher.
    internal static bool MatchesLauncherWindowTitle(string windowTitle, string launcherTitle)
    {
        return !string.IsNullOrWhiteSpace(launcherTitle) &&
            windowTitle.Contains(launcherTitle, StringComparison.OrdinalIgnoreCase);
    }

    internal static string CreateLauncherWindowTitle(ManagedProcessKind kind, string launcherPath)
    {
        var titlePrefix = CreateLauncherWindowTitlePrefix(kind, launcherPath);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(launcherPath)), 0, 3).ToLowerInvariant();
        return SanitizeConsoleTitle($"{titlePrefix} - {hash}");
    }

    private static string CreateLauncherWindowTitlePrefix(ManagedProcessKind kind, string launcherPath)
    {
        var serverName = Path.GetFileName(ResolveGameInstallDirectory(launcherPath, null)) ??
            Path.GetFileName(Path.GetDirectoryName(launcherPath)) ??
            "server";
        return SanitizeConsoleTitle($"WRSM {kind} - {serverName}");
    }

    private static string SanitizeConsoleTitle(string title)
    {
        var builder = new StringBuilder(title.Length);
        foreach (var character in title)
        {
            builder.Append(character is '&' or '|' or '<' or '>' or '^' or '"' ? '-' : character);
        }

        return builder.ToString();
    }

    private static bool TryIsProcessRunning(Process process, out bool running)
    {
        try
        {
            running = !process.HasExited;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            running = false;
            return false;
        }
    }

    private static bool TryReadMainWindowTitle(Process process, out string title)
    {
        try
        {
            title = process.MainWindowTitle;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            title = "";
            return false;
        }
    }

    private static string ResolveGameInstallDirectory(string launcherPath, string? configuredGameDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredGameDirectory) && Directory.Exists(configuredGameDirectory))
        {
            return Path.GetFullPath(configuredGameDirectory);
        }

        var fileName = Path.GetFileName(launcherPath);
        if (fileName.Equals("WindroseServer-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase))
        {
            var directory = Directory.GetParent(launcherPath);
            for (var i = 0; i < 3 && directory is not null; i++)
            {
                directory = directory.Parent;
            }

            if (directory is not null)
            {
                return directory.FullName;
            }
        }

        return Path.GetDirectoryName(launcherPath) ?? AppContext.BaseDirectory;
    }

    private static async Task BuildWindrosePlusConfigAsync(
        string installDirectory,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var script = Path.Combine(installDirectory, "windrose_plus", "tools", "WindrosePlus-BuildPak.ps1");
        if (!File.Exists(script))
        {
            return;
        }

        var powershell = ResolvePowerShellExecutable();
        var startInfo = new ProcessStartInfo
        {
            FileName = powershell,
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" -ServerDir \"{installDirectory}\" -RemoveStalePak",
            WorkingDirectory = installDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        log("Checking WindrosePlus config overrides.");
        await RunChildProcessAsync(startInfo, "WindrosePlus config build", log, cancellationToken, ConfigBuildTimeout);
    }

    private static string ResolvePowerShellExecutable()
    {
        return CommandExists("pwsh.exe") ? "pwsh.exe" : "powershell.exe";
    }

    private static bool CommandExists(string executable)
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return paths.Any(path => File.Exists(Path.Combine(path, executable)));
    }


    // Stops processes in three steps: every process is asked to shut down (a game server by Ctrl+C on its
    // console), all of them share one grace period, and only the survivors are killed. Launcher shells (cmd
    // hosts) are handled last because they only exist to run the game.
    internal async Task StopProcessesAsync(
        ManagedProcessKind kind,
        IReadOnlyList<Process> processes,
        IReadOnlyList<Process> launcherHosts,
        TimeSpan gracePeriod,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        // Processes on a console that already received a Ctrl+C. A second Ctrl+C on the same console is never
        // sent: an Unreal Engine server treats a repeated one as an order to exit immediately.
        var signaledProcessIds = new HashSet<int>();
        var pending = new List<PendingStop>();
        foreach (var process in processes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stop = await RequestShutdownAsync(kind, process, signaledProcessIds, log, cancellationToken);
            if (stop is not null)
            {
                pending.Add(stop);
            }
        }

        await WaitForExitAsync(
            pending.Where(stop => stop.ShutdownRequested).Select(stop => stop.Process).ToList(),
            gracePeriod,
            cancellationToken);
        foreach (var stop in pending)
        {
            await FinishStopAsync(kind, stop, gracePeriod, log, cancellationToken);
        }

        // With game processes found, the shell shares their console and was covered by their shutdown request.
        // Without any, the shell is the only handle on the game, so its console is signaled directly.
        var signalHosts = processes.Count == 0;
        var launcherHostIds = launcherHosts.Select(host => host.Id).ToHashSet();
        foreach (var host in launcherHosts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await StopLauncherHostAsync(
                kind,
                host,
                launcherHostIds,
                signaledProcessIds,
                signalHosts,
                gracePeriod,
                log,
                cancellationToken);
        }
    }

    private async Task<PendingStop?> RequestShutdownAsync(
        ManagedProcessKind kind,
        Process process,
        HashSet<int> signaledProcessIds,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        if (TryHasExited(process))
        {
            return null;
        }

        var processName = process.ProcessName;
        var processId = process.Id;
        var shutdownRequested = false;
        if (kind is ManagedProcessKind.Game or ManagedProcessKind.WindrosePlusDashboard)
        {
            // Ctrl+C is the request an Unreal Engine server acts on to save and exit, and the one the dashboard's
            // PowerShell script unwinds on (its finally block stops the HTTP listener). The window is never closed
            // after a delivered Ctrl+C: closing the console window raises a second, forced control event, which
            // ends the process within seconds and cuts the grace period (and the world save) short.
            if (signaledProcessIds.Contains(processId))
            {
                log($"{processName} (PID {processId}) shares a console that already received the Ctrl+C shutdown request.");
                shutdownRequested = true;
            }
            else
            {
                var result = await RequestCtrlCAsync(processName, processId, signaledProcessIds, log, cancellationToken);
                shutdownRequested = result.Succeeded;
            }

            // Only without a delivered Ctrl+C is the window close a last resort. It is a forced stop that gives
            // the server no time to save, so it is reported as one.
            if (!shutdownRequested && _closeMainWindow(process))
            {
                log($"{processName} (PID {processId}) could not be asked to shut down gracefully; closing its console window.{SaveRiskWarning(kind)}");
                shutdownRequested = true;
            }
        }
        else if (_closeMainWindow(process))
        {
            shutdownRequested = true;
        }

        return new PendingStop(process, processName, processId, shutdownRequested);
    }

    private async Task<ConsoleCtrlResult> RequestCtrlCAsync(
        string processName,
        int processId,
        HashSet<int> signaledProcessIds,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        ConsoleCtrlResult result;
        try
        {
            result = await _consoleCtrl.RequestAsync(processId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = ConsoleCtrlResult.Failure(ex.Message);
        }

        if (result.Succeeded)
        {
            signaledProcessIds.Add(processId);
            signaledProcessIds.UnionWith(result.ConsoleProcessIds);
            log($"Requested graceful shutdown (Ctrl+C) for {processName} (PID {processId}).");
        }
        else
        {
            log($"Could not request graceful shutdown (Ctrl+C) for {processName} (PID {processId}): {result.Detail.TrimEnd('.')}.");
        }

        return result;
    }

    private static async Task FinishStopAsync(
        ManagedProcessKind kind,
        PendingStop stop,
        TimeSpan gracePeriod,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        if (!TryHasExited(stop.Process))
        {
            var saveWarning = SaveRiskWarning(kind);
            if (stop.ShutdownRequested)
            {
                log($"{kind} did not exit within {(int)gracePeriod.TotalSeconds}s; forcing termination.{saveWarning}");
            }
            else
            {
                log($"{kind} could not be asked to shut down (Ctrl+C was not delivered and no window accepts a close request); forcing termination.{saveWarning}");
            }

            await KillAsync(stop.Process, log, cancellationToken);
        }

        log($"Stopped {kind} process {stop.Name} ({stop.Id}).");
    }

    // A launcher shell is not the game. Once the game has exited it is removed without a save warning; it only
    // earns the warning when it is the sole handle on a game that does not exit.
    private async Task StopLauncherHostAsync(
        ManagedProcessKind kind,
        Process host,
        HashSet<int> launcherHostIds,
        HashSet<int> signaledProcessIds,
        bool signalHost,
        TimeSpan gracePeriod,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        if (TryHasExited(host))
        {
            return;
        }

        var hostName = host.ProcessName;
        var hostId = host.Id;
        if (signalHost && !signaledProcessIds.Contains(hostId))
        {
            var result = await RequestCtrlCAsync(hostName, hostId, signaledProcessIds, log, cancellationToken);
            if (result.Succeeded)
            {
                var peerIds = result.ConsoleProcessIds
                    .Where(id => id != hostId && !launcherHostIds.Contains(id))
                    .ToArray();
                if (!await WaitForProcessIdsToExitAsync(peerIds, gracePeriod, cancellationToken))
                {
                    log($"{kind} did not exit within {(int)gracePeriod.TotalSeconds}s; forcing termination.{SaveRiskWarning(kind)}");
                    await KillAsync(host, log, cancellationToken);
                }
            }
        }

        // The shell can linger after the game is gone: cmd asks "Terminate batch job (Y/N)?" and nobody answers.
        if (!await WaitForExitAsync([host], LauncherHostSettleTimeout, cancellationToken))
        {
            await KillAsync(host, log, cancellationToken);
        }

        log($"Stopped {kind} process {hostName} ({hostId}).");
    }

    private static string SaveRiskWarning(ManagedProcessKind kind)
    {
        return kind == ManagedProcessKind.Game ? " The world save may be incomplete." : "";
    }

    private static bool TryCloseMainWindow(Process process)
    {
        try
        {
            return process.CloseMainWindow();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    // Waits until every process has exited. Returns false when the timeout elapsed first.
    private static async Task<bool> WaitForExitAsync(
        IReadOnlyCollection<Process> processes,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (processes.Count == 0)
        {
            return true;
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await Task.WhenAll(processes.Select(process => process.WaitForExitAsync(timeoutSource.Token)));
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForProcessIdsToExitAsync(
        IReadOnlyCollection<int> processIds,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var processes = new List<Process>();
        try
        {
            foreach (var processId in processIds)
            {
                try
                {
                    processes.Add(Process.GetProcessById(processId));
                }
                catch (ArgumentException)
                {
                    // Already gone.
                }
            }

            return await WaitForExitAsync(processes, timeout, cancellationToken);
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    // Kills the process and its tree and waits for it to be gone. The wait is bounded: a process that survives a kill
    // (it is stuck in the kernel, or the account may not terminate it) fails the stop with its identity instead of
    // holding the operation slot until WRSM shuts down.
    private static async Task KillAsync(Process process, Action<string> log, CancellationToken cancellationToken)
    {
        var identity = Describe(process);
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (TryHasExited(process))
        {
            // The process exited between the check and the kill.
        }
        catch (AggregateException ex)
        {
            // Part of the tree could not be terminated; the wait below shows whether the process itself is gone.
            log($"Not every process in the tree of {identity} could be terminated: {Describe(ex)}");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(PostKillWaitTimeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"{identity} did not exit within {FormatDuration(PostKillWaitTimeout)} after it was killed.");
        }
    }

    private static string Describe(Process process)
    {
        try
        {
            return $"{process.ProcessName} (PID {process.Id})";
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return $"process {process.Id}";
        }
    }

    private static bool TryHasExited(Process process)
    {
        return TryIsProcessRunning(process, out var running) && !running;
    }

    private sealed record PendingStop(Process Process, string Name, int Id, bool ShutdownRequested);

    private sealed class ProcessScan : IDisposable
    {
        public ProcessScan(
            List<Process> owned,
            List<ForeignProcessInfo> foreign,
            HashSet<int> launcherHostIds,
            int unreadableScriptHostCount)
        {
            Owned = owned;
            Foreign = foreign;
            LauncherHostIds = launcherHostIds;
            UnreadableScriptHostCount = unreadableScriptHostCount;
        }

        public IReadOnlyList<Process> Owned { get; }

        public IReadOnlyList<ForeignProcessInfo> Foreign { get; }

        // Subset of Owned that are launcher shells (cmd hosts) rather than game processes.
        public IReadOnlySet<int> LauncherHostIds { get; }

        // powershell/pwsh processes (dashboard scans only) that are running but whose command line could not be read.
        public int UnreadableScriptHostCount { get; }

        public void Dispose()
        {
            foreach (var process in Owned)
            {
                process.Dispose();
            }
        }
    }
}

public sealed record GameLaunchTarget(string ExecutablePath, string InstallDirectory);

// Test seams for the parts of the process manager that talk to the OS. Unset members use the real behavior.
internal sealed class WindowsServerProcessManagerHooks
{
    // Process.CloseMainWindow: for a console process this closes its console window, which the OS answers with a
    // close event that terminates the process shortly after.
    public Func<Process, bool>? CloseMainWindow { get; init; }

    // Reads the full executable path of a process; null means unreadable.
    public Func<Process, string?>? ReadImagePath { get; init; }

    // Reads the command line a process was started with; null means unreadable.
    public Func<Process, string?>? ReadCommandLine { get; init; }

    // How long the dashboard gets to exit after the Ctrl+C before it is terminated.
    public TimeSpan? DashboardStopTimeout { get; init; }

    // Opens a TCP connection to host:port and reports whether something accepted it.
    public Func<string, int, CancellationToken, Task<bool>>? CanConnect { get; init; }

    // Launches a game or dashboard process. The returned handle is disposed by the manager.
    public Func<ProcessStartInfo, Process?>? StartProcess { get; init; }

    // How long a started game settles before it is confirmed running, and how long a launcher that is still running
    // may take to bring the game process up.
    public TimeSpan? GameStartSettleDelay { get; init; }

    public TimeSpan? GameStartConfirmTimeout { get; init; }
}

// Decides whether an executable belongs to a server install by comparing normalized full paths.
internal static class ProcessPathScope
{
    // Returns the directories plus, for each one that exists, its final path with every junction and symlink
    // resolved (including links in ancestor directories). The OS reports a process image by that final path,
    // so a server installed behind a junction must be recognized by either spelling. A directory that cannot
    // be resolved contributes only its configured path.
    public static IReadOnlyList<string> WithResolvedPaths(IEnumerable<string> directories)
    {
        var result = new List<string>();
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            AddIfNew(result, directory);
            var resolved = FinalPathName.TryResolveDirectory(directory);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                AddIfNew(result, resolved);
            }
        }

        return result;
    }

    private static void AddIfNew(List<string> paths, string path)
    {
        if (!paths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            paths.Add(path);
        }
    }

    public static bool IsInsideAny(string? executablePath, IEnumerable<string> directories)
    {
        foreach (var directory in directories)
        {
            if (IsInsideDirectory(executablePath, directory))
            {
                return true;
            }
        }

        return false;
    }

    // True when path is located below directory. Matching is case-insensitive and respects directory
    // boundaries, so C:\Windrose\Server does not match C:\Windrose\ServerTwo. An unreadable (null/blank) or
    // unparseable path is never inside anything.
    public static bool IsInsideDirectory(string? path, string? directory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(path.Trim()) || !Path.IsPathFullyQualified(directory.Trim()))
        {
            return false;
        }

        string fullPath;
        string fullDirectory;
        try
        {
            fullPath = Path.GetFullPath(path.Trim());
            fullDirectory = Path.GetFullPath(directory.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(fullDirectory);
        var prefix = trimmed.EndsWith(Path.DirectorySeparatorChar) ? trimmed : trimmed + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

// Reads the full executable path of a running process, which Process.ProcessName alone cannot provide.
internal static class ProcessImagePath
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInsufficientBuffer = 122;

    // Returns null when the path cannot be read (for example a protected process); callers treat that as
    // "not owned".
    public static string? TryGet(Process process)
    {
        int processId;
        try
        {
            processId = process.Id;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        var path = TryQueryImagePath(processId);
        if (!string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        try
        {
            return process.MainModule?.FileName;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    private static string? TryQueryImagePath(int processId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            return null;
        }

        foreach (var capacity in new[] { 1024u, 32768u })
        {
            var buffer = new StringBuilder((int)capacity);
            var size = capacity;
            if (QueryFullProcessImageNameW(handle, 0, buffer, ref size))
            {
                return buffer.ToString(0, (int)size);
            }

            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
            {
                return null;
            }
        }

        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        SafeProcessHandle process,
        uint flags,
        StringBuilder exeName,
        ref uint size);
}

// Resolves a directory to the path the OS itself reports: junctions, symlinks and 8.3 short names are expanded.
internal static class FinalPathName
{
    private const uint FileShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint VolumeNameDos = 0;

    // Returns null when the path is not a fully qualified existing directory or cannot be opened; callers then
    // keep using the raw path.
    public static string? TryResolveDirectory(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path.Trim()))
        {
            return null;
        }

        // Access 0 is enough to query the path; FILE_FLAG_BACKUP_SEMANTICS is what allows opening a directory.
        using var handle = CreateFileW(
            path.Trim(),
            0,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }

        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, VolumeNameDos);
        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, VolumeNameDos);
        }

        if (length == 0 || length >= buffer.Capacity)
        {
            return null;
        }

        return StripExtendedPrefix(buffer.ToString(0, (int)length));
    }

    // GetFinalPathNameByHandle returns \\?\C:\dir or \\?\UNC\server\share\dir; callers compare plain paths.
    public static string StripExtendedPrefix(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        const string extendedPrefix = @"\\?\";
        if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[uncPrefix.Length..];
        }

        return path.StartsWith(extendedPrefix, StringComparison.Ordinal) ? path[extendedPrefix.Length..] : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        StringBuilder filePath,
        uint filePathLength,
        uint flags);
}
