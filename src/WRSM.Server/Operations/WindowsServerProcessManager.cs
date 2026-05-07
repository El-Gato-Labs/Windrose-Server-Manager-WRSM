using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using WRSM.Server.Config;
using WRSM.Server.Security;

namespace WRSM.Server.Operations;

public sealed class WindowsServerProcessManager : IServerProcessManager
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);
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

    private readonly WrsmConfig _config;

    public WindowsServerProcessManager(WrsmConfig config)
    {
        _config = config;
    }

    public Task<ManagedProcessSnapshot> GetProcessAsync(
        ManagedProcessKind kind,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var processNames = GetProcessNames(kind);
        if (processNames.Count == 0)
        {
            return Task.FromResult(new ManagedProcessSnapshot(
                kind,
                ManagedProcessState.Unknown,
                null,
                "No process names configured"));
        }

        foreach (var process in FindConfiguredProcesses(processNames))
        {
            using (process)
            {
                if (process.HasExited)
                {
                    continue;
                }

                return Task.FromResult(new ManagedProcessSnapshot(
                    kind,
                    ManagedProcessState.Running,
                    process.Id,
                    process.ProcessName));
            }
        }

        return Task.FromResult(new ManagedProcessSnapshot(
            kind,
            ManagedProcessState.Stopped,
            null,
            "No matching process"));
    }

    public Task StartAsync(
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
            return StartGameAsync(launcherPath, log, cancellationToken);
        }

        var startInfo = CreateLauncherStartInfo(kind, launcherPath);
        Process.Start(startInfo)?.Dispose();
        log($"Started {kind} using {launcherPath}.");
        return Task.CompletedTask;
    }

    private async Task StartGameAsync(
        string launcherPath,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        var target = ResolveGameLaunchTarget(launcherPath, _config.Operations.GameDirectory);
        await BuildWindrosePlusConfigAsync(target.InstallDirectory, log, cancellationToken);

        var startInfo = CreateGameServerStartInfo(target.ExecutablePath, target.InstallDirectory);
        Process.Start(startInfo)?.Dispose();
        log($"Started Game using {target.ExecutablePath}.");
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
        var processes = FindConfiguredProcesses(kind).ToArray();
        if (processes.Length == 0)
        {
            throw new InvalidOperationException($"No running {kind} process was found.");
        }

        foreach (var process in processes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await StopProcessAsync(kind, process, log, cancellationToken);
        }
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

        using var process = new Process { StartInfo = startInfo };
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

        log($"Running SteamCMD update for app {_config.Operations.SteamAppId}.");
        if (!process.Start())
        {
            throw new InvalidOperationException("SteamCMD failed to start.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"SteamCMD exited with code {process.ExitCode}.");
        }
    }

    private IEnumerable<Process> FindConfiguredProcesses(ManagedProcessKind kind)
    {
        return FindConfiguredProcesses(GetProcessNames(kind))
            .Concat(FindLauncherHostProcesses(kind))
            .GroupBy(process => process.Id)
            .Select(group => group.First());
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

    private IEnumerable<Process> FindLauncherHostProcesses(ManagedProcessKind kind)
    {
        if (kind != ManagedProcessKind.Game)
        {
            yield break;
        }

        var launcherPath = GetLauncherPath(kind);
        if (string.IsNullOrWhiteSpace(launcherPath))
        {
            yield break;
        }

        var title = CreateLauncherWindowTitle(kind, launcherPath);
        var titlePrefix = CreateLauncherWindowTitlePrefix(kind, launcherPath) + " - ";
        foreach (var process in FindConfiguredProcesses(["cmd"]))
        {
            if (!TryIsProcessRunning(process, out var running) || !running)
            {
                process.Dispose();
                continue;
            }

            if (TryReadMainWindowTitle(process, out var windowTitle) &&
                (windowTitle.Contains(title, StringComparison.OrdinalIgnoreCase) ||
                    windowTitle.Contains(titlePrefix, StringComparison.OrdinalIgnoreCase)))
            {
                yield return process;
            }
            else
            {
                process.Dispose();
            }
        }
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

        using var process = new Process { StartInfo = startInfo };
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

        log("Checking WindrosePlus config overrides.");
        if (!process.Start())
        {
            throw new InvalidOperationException("WindrosePlus config build failed to start.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"WindrosePlus config build exited with code {process.ExitCode}.");
        }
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

    private static async Task StopProcessAsync(
        ManagedProcessKind kind,
        Process process,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        using (process)
        {
            if (process.HasExited)
            {
                return;
            }

            var closed = process.CloseMainWindow();
            if (closed)
            {
                try
                {
                    await process.WaitForExitAsync(cancellationToken).WaitAsync(StopTimeout, cancellationToken);
                }
                catch (TimeoutException)
                {
                    // Fall through to forced termination below.
                }
            }

            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(cancellationToken);
            }

            log($"Stopped {kind} process {process.ProcessName} ({process.Id}).");
        }
    }
}

public sealed record GameLaunchTarget(string ExecutablePath, string InstallDirectory);
