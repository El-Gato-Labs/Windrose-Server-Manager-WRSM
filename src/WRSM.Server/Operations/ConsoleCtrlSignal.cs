using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace WRSM.Server.Operations;

// Asks the console a process is attached to to deliver Ctrl+C to every process on it. Unreal Engine dedicated
// servers treat Ctrl+C as a request to shut down and save. Process.CloseMainWindow is no substitute: for a
// console application it closes the console window, which Windows answers with a close event that terminates
// the process within about five seconds, and the server reads a second control event as an order to exit
// immediately. It is therefore never used after a delivered Ctrl+C.
internal interface IConsoleCtrlSignal
{
    Task<ConsoleCtrlResult> RequestAsync(int processId, CancellationToken cancellationToken = default);
}

// ConsoleProcessIds lists every process that was attached to the target's console when the event was raised
// (the target itself, its launcher shell, helper children); they all received the same Ctrl+C.
internal sealed record ConsoleCtrlResult(bool Succeeded, string Detail, IReadOnlyList<int> ConsoleProcessIds)
{
    public static ConsoleCtrlResult Failure(string detail)
    {
        return new ConsoleCtrlResult(false, detail, []);
    }
}

// Where the short-lived helper process comes from: FileName plus the arguments that precede the helper switch.
internal sealed record ConsoleCtrlHelperCommand(string FileName, IReadOnlyList<string> LeadingArguments)
{
    // Published WRSM runs as its own app host (WRSM.Server.exe), which can be launched directly to act as the
    // helper. When WRSM runs through the dotnet host, or inside another host such as a test runner, the helper
    // is `dotnet WRSM.Server.dll`.
    public static ConsoleCtrlHelperCommand Resolve(ConsoleCtrlHelperEnvironment environment)
    {
        var processIsDotnetHost = IsDotnetHost(environment.ProcessPath);
        if (environment.RunningAsWrsmApp &&
            !string.IsNullOrWhiteSpace(environment.ProcessPath) &&
            !processIsDotnetHost)
        {
            return new ConsoleCtrlHelperCommand(environment.ProcessPath, []);
        }

        if (string.IsNullOrWhiteSpace(environment.AssemblyLocation))
        {
            throw new InvalidOperationException(
                "The WRSM assembly has no file location, so the Ctrl+C helper cannot be launched.");
        }

        var dotnetHost = processIsDotnetHost && File.Exists(environment.ProcessPath)
            ? environment.ProcessPath!
            : FindDotnetHost(environment);
        return new ConsoleCtrlHelperCommand(dotnetHost, [environment.AssemblyLocation]);
    }

    private static bool IsDotnetHost(string? processPath)
    {
        return !string.IsNullOrWhiteSpace(processPath) &&
            Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
    }

    private static string FindDotnetHost(ConsoleCtrlHelperEnvironment environment)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(environment.DotnetHostPath))
        {
            candidates.Add(environment.DotnetHostPath);
        }

        // <root>\shared\Microsoft.NETCore.App\<version>\ is the runtime directory of a framework-dependent app.
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(
            Path.TrimEndingDirectorySeparator(environment.RuntimeDirectory))));
        if (!string.IsNullOrWhiteSpace(root))
        {
            candidates.Add(Path.Combine(root, "dotnet.exe"));
        }

        if (!string.IsNullOrWhiteSpace(environment.DotnetRoot))
        {
            candidates.Add(Path.Combine(environment.DotnetRoot, "dotnet.exe"));
        }

        var found = candidates.FirstOrDefault(File.Exists);
        return found ?? throw new InvalidOperationException(
            "The dotnet host could not be located, so the Ctrl+C helper cannot be launched. " +
            "Run WRSM from its WRSM.Server.exe or set DOTNET_ROOT.");
    }
}

internal sealed record ConsoleCtrlHelperEnvironment(
    string? ProcessPath,
    bool RunningAsWrsmApp,
    string AssemblyLocation,
    string? DotnetHostPath,
    string? DotnetRoot,
    string RuntimeDirectory)
{
    public static ConsoleCtrlHelperEnvironment Current()
    {
        return new ConsoleCtrlHelperEnvironment(
            Environment.ProcessPath,
            System.Reflection.Assembly.GetEntryAssembly() == typeof(Program).Assembly,
            typeof(Program).Assembly.Location,
            Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"),
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            RuntimeEnvironment.GetRuntimeDirectory());
    }
}

// Parent side: runs the helper as a separate process. The helper has to detach from its own console and attach
// to the target's, which this process must never do because WRSM would lose its own console.
internal sealed class ConsoleCtrlSignal : IConsoleCtrlSignal
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly Func<ConsoleCtrlHelperCommand> _resolveHelper;
    private readonly TimeSpan _timeout;

    public ConsoleCtrlSignal()
        : this(() => ConsoleCtrlHelperCommand.Resolve(ConsoleCtrlHelperEnvironment.Current()), DefaultTimeout)
    {
    }

    public ConsoleCtrlSignal(Func<ConsoleCtrlHelperCommand> resolveHelper, TimeSpan timeout)
    {
        _resolveHelper = resolveHelper;
        _timeout = timeout;
    }

    public async Task<ConsoleCtrlResult> RequestAsync(int processId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processId);
        if (!OperatingSystem.IsWindows())
        {
            return ConsoleCtrlResult.Failure("Ctrl+C delivery is only supported on Windows.");
        }

        // Ctrl+C reaches every process on the target's console. If that console is WRSM's own, the signal
        // would hit WRSM and anything else running in its terminal, so refuse before launching anything.
        if (processId == Environment.ProcessId || ConsoleNative.GetAttachedProcessIds().Contains(processId))
        {
            return ConsoleCtrlResult.Failure(
                "the process shares WRSM's own console, so a Ctrl+C would also reach WRSM");
        }

        ConsoleCtrlHelperCommand command;
        try
        {
            command = _resolveHelper();
        }
        catch (InvalidOperationException ex)
        {
            return ConsoleCtrlResult.Failure(ex.Message);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = command.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in command.LeadingArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add(ConsoleCtrlHelper.Argument);
        startInfo.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));

        Process? helper;
        try
        {
            helper = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return ConsoleCtrlResult.Failure($"the Ctrl+C helper could not be started: {ex.Message}");
        }

        if (helper is null)
        {
            return ConsoleCtrlResult.Failure("the Ctrl+C helper could not be started");
        }

        using (helper)
        {
            var output = helper.StandardOutput.ReadToEndAsync();
            var error = helper.StandardError.ReadToEndAsync();
            try
            {
                await helper.WaitForExitAsync(cancellationToken).WaitAsync(_timeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                await StopHelperAsync(helper, output, error);
                return ConsoleCtrlResult.Failure(
                    $"the Ctrl+C helper did not finish within {(int)_timeout.TotalSeconds}s");
            }
            catch (OperationCanceledException)
            {
                await StopHelperAsync(helper, output, error);
                throw;
            }

            return Interpret(helper.ExitCode, await output, await error, helper.Id);
        }
    }

    private static ConsoleCtrlResult Interpret(int exitCode, string output, string error, int helperProcessId)
    {
        if (exitCode == 0)
        {
            var consoleProcessIds = ConsoleCtrlHelper.ParseProcessList(output)
                .Where(id => id != helperProcessId)
                .ToArray();
            return new ConsoleCtrlResult(true, "", consoleProcessIds);
        }

        var detail = error.Trim();
        if (detail.Length == 0)
        {
            detail = $"the Ctrl+C helper exited with code {exitCode}";
        }

        return ConsoleCtrlResult.Failure(detail);
    }

    private static async Task StopHelperAsync(Process helper, Task<string> output, Task<string> error)
    {
        try
        {
            helper.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // The helper exited on its own while we were giving up on it.
        }

        try
        {
            await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            // Only the helper's diagnostics are lost.
        }
    }
}

// Helper side. WRSM.Server.exe --wrsm-send-ctrl-c <pid> attaches to the console of <pid>, raises Ctrl+C there
// and exits. It runs in its own process so that WRSM never gives up or changes its own console. Output is
// ASCII only because the parent reads it through a pipe.
internal static class ConsoleCtrlHelper
{
    public const string Argument = "--wrsm-send-ctrl-c";
    public const string ProcessListPrefix = "console-processes:";
    public const int ExitInvalidArguments = 1;
    public const int ExitAttachFailed = 2;
    public const int ExitSignalFailed = 3;
    public const int ExitIgnoreHandlerFailed = 4;

    private const uint CtrlCEvent = 0;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidHandle = 6;
    private const int ErrorGeneralFailure = 31;
    private static readonly TimeSpan DispatchDelay = TimeSpan.FromMilliseconds(150);

    // Any invocation that starts with the switch belongs to the helper, so malformed arguments fail fast
    // instead of falling through to the web host.
    public static bool IsHelperInvocation(string[] args)
    {
        return args.Length > 0 && string.Equals(args[0], Argument, StringComparison.Ordinal);
    }

    public static int Run(string[] args)
    {
        // Touch both writers while the original console is still attached so the standard handles are bound.
        var output = Console.Out;
        var error = Console.Error;
        if (args.Length != 2 ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var processId) ||
            processId <= 0)
        {
            TryWriteLine(error, $"Usage: {Argument} <process id>");
            return ExitInvalidArguments;
        }

        var exitCode = Execute(processId, out var message, out var consoleProcessIds);
        if (exitCode == 0)
        {
            TryWriteLine(output, ProcessListPrefix + string.Join(',', consoleProcessIds));
        }
        else
        {
            TryWriteLine(error, message);
        }

        return exitCode;
    }

    public static IReadOnlyList<int> ParseProcessList(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith(ProcessListPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            return line[ProcessListPrefix.Length..]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(value => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0)
                .ToArray();
        }

        return [];
    }

    // Never call this in a process that must keep its console: it detaches from it.
    private static int Execute(int processId, out string message, out IReadOnlyList<int> consoleProcessIds)
    {
        consoleProcessIds = [];
        if (!OperatingSystem.IsWindows())
        {
            message = "Ctrl+C delivery is only supported on Windows.";
            return ExitAttachFailed;
        }

        // Leave the console this helper started with. It fails harmlessly when the helper has none.
        ConsoleNative.FreeConsole();
        if (!ConsoleNative.AttachConsole((uint)processId))
        {
            message = Describe($"AttachConsole({processId.ToString(CultureInfo.InvariantCulture)})", Marshal.GetLastPInvokeError());
            return ExitAttachFailed;
        }

        try
        {
            // The event goes to every process on the console, this helper included, so ignore it here first.
            if (!ConsoleNative.SetConsoleCtrlHandler(IntPtr.Zero, true))
            {
                message = Describe("SetConsoleCtrlHandler", Marshal.GetLastPInvokeError());
                return ExitIgnoreHandlerFailed;
            }

            consoleProcessIds = ConsoleNative.GetAttachedProcessIds();
            if (!ConsoleNative.GenerateConsoleCtrlEvent(CtrlCEvent, 0))
            {
                message = Describe("GenerateConsoleCtrlEvent", Marshal.GetLastPInvokeError());
                return ExitSignalFailed;
            }

            // Give the console host time to dispatch the event before this helper detaches and exits.
            Thread.Sleep(DispatchDelay);
            message = "";
            return 0;
        }
        finally
        {
            ConsoleNative.FreeConsole();
        }
    }

    private static string Describe(string api, int win32Error)
    {
        var reason = win32Error switch
        {
            ErrorAccessDenied => "access denied; the process may be elevated or owned by another user",
            ErrorInvalidHandle or ErrorGeneralFailure => "the process has no console or has already exited",
            _ => "unexpected failure"
        };
        return $"{api} failed with Win32 error {win32Error.ToString(CultureInfo.InvariantCulture)} ({reason})";
    }

    private static void TryWriteLine(TextWriter writer, string text)
    {
        try
        {
            writer.WriteLine(text);
            writer.Flush();
        }
        catch (IOException)
        {
            // The helper may have detached from the only console its output pointed at; the exit code still tells
            // the parent what happened.
        }
    }
}

internal static class ConsoleNative
{
    // The "ignore Ctrl+C" attribute is inherited by child processes. WRSM can itself be started with it set
    // (for example by a launcher that creates a new process group), and the game would then ignore the Ctrl+C
    // that graceful stop sends and be force-killed. Clearing it before launching keeps graceful stop working.
    public static void AllowCtrlCForChildProcesses()
    {
        if (OperatingSystem.IsWindows())
        {
            SetConsoleCtrlHandler(IntPtr.Zero, false);
        }
    }

    // Processes attached to the console of the calling process; empty when the caller has no console.
    public static IReadOnlyList<int> GetAttachedProcessIds()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var capacity = 16u;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = new uint[capacity];
            var count = GetConsoleProcessList(buffer, capacity);
            if (count == 0)
            {
                return [];
            }

            if (count <= capacity)
            {
                return buffer.Take((int)count).Select(id => (int)id).ToArray();
            }

            capacity = count + 8;
        }

        return [];
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetConsoleCtrlHandler(IntPtr handlerRoutine, [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);
}
