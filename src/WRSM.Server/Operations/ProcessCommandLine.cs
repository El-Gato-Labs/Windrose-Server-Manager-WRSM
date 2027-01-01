using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WRSM.Server.Operations;

// Reads the command line another process was started with. Neither Process nor the image path says what a
// powershell.exe is running, and a script host from System32 can only be attributed to an install by the script it
// was told to run.
internal static class ProcessCommandLine
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    // PROCESS_INFORMATION_CLASS.ProcessCommandLineInformation: a UNICODE_STRING followed by its characters. It is
    // available with limited query access (Windows 8.1 and later), so no debug privilege is needed.
    private const int ProcessCommandLineInformation = 60;

    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private const uint StatusBufferOverflow = 0x80000005;
    private const uint StatusBufferTooSmall = 0xC0000023;
    private const int InitialBufferBytes = 4096;
    private const int MaxBufferBytes = 1 << 20;

    // Returns null when the command line cannot be read (the process exited, belongs to another account or is
    // protected). Callers treat that as "not owned": a process is never attributed to an install by guesswork.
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

        return TryGet(processId);
    }

    public static string? TryGet(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0)
        {
            return null;
        }

        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid)
        {
            return null;
        }

        var size = InitialBufferBytes;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQueryInformationProcess(
                    handle,
                    ProcessCommandLineInformation,
                    buffer,
                    (uint)size,
                    out var required);
                if (status == 0)
                {
                    return ReadUnicodeString(buffer, size);
                }

                if (status is not (StatusInfoLengthMismatch or StatusBufferOverflow or StatusBufferTooSmall))
                {
                    return null;
                }

                size = (int)Math.Min(Math.Max(required, (uint)size * 2), MaxBufferBytes);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return null;
    }

    // UNICODE_STRING: USHORT Length (bytes), USHORT MaximumLength, then a pointer to the characters, which for this
    // information class lie inside the same buffer. A pointer outside the buffer is never followed.
    private static string? ReadUnicodeString(IntPtr buffer, int bufferSize)
    {
        var pointerOffset = IntPtr.Size == 8 ? 8 : 4;
        if (bufferSize < pointerOffset + IntPtr.Size)
        {
            return null;
        }

        var length = (ushort)Marshal.ReadInt16(buffer, 0);
        if (length == 0)
        {
            return "";
        }

        var characters = Marshal.ReadIntPtr(buffer, pointerOffset);
        var start = characters.ToInt64() - buffer.ToInt64();
        if (start < pointerOffset + IntPtr.Size || start + length > bufferSize)
        {
            return null;
        }

        return Marshal.PtrToStringUni(characters, length / 2);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        int processId);

    [DllImport("ntdll.dll")]
    private static extern uint NtQueryInformationProcess(
        SafeProcessHandle process,
        int informationClass,
        IntPtr information,
        uint informationLength,
        out uint returnLength);
}

// Decides whether a process command line runs a given script by comparing normalized full paths. The process is
// attributed to an install only when the script is what it was started to run (the -File / -f target or the first
// positional argument of powershell, the /c target of cmd), never because the path appears somewhere in its text: a
// `powershell -Command "Get-Content <script>"` reads the script, it does not run the dashboard.
internal static class CommandLinePathMatcher
{
    // powershell/pwsh switches that take a value, so the value is not mistaken for a positional script path.
    private static readonly HashSet<string> PowerShellValueSwitches = new(StringComparer.OrdinalIgnoreCase)
    {
        "executionpolicy", "ep", "windowstyle", "w", "configurationname", "config", "inputformat", "in",
        "outputformat", "o", "of", "version", "psconsolefile", "workingdirectory", "wd", "custompipename"
    };

    // Switches after which the rest of the command line is command text, not a script to run.
    private static readonly HashSet<string> PowerShellCommandSwitches = new(StringComparer.OrdinalIgnoreCase)
    {
        "command", "c", "commandwithargs", "cwa", "encodedcommand", "ec", "e"
    };

    // `\\` inside a path is a single separator (a batch file's %~dp0 followed by `\server` yields one), except at the
    // start, where it introduces a UNC path.
    private static readonly System.Text.RegularExpressions.Regex RepeatedSeparators =
        new(@"(?<=[^\s\\])\\{2,}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex CurrentDirectorySegment =
        new(@"\\\.(?=\\)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex ParentDirectorySegment =
        new(@"\\(?!\.\.(?:\\|$))[^\\]+\\\.\.(?=\\|$)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // True when the command line starts powershell/pwsh to run one of the script paths. A blank or unreadable command
    // line runs nothing.
    public static bool RunsPowerShellScript(string? commandLine, IEnumerable<string> scriptPaths)
    {
        var targets = NormalizeCandidates(scriptPaths);
        if (targets.Count == 0)
        {
            return false;
        }

        var tokens = Tokenize(commandLine);
        for (var i = 1; i < tokens.Count; i++)
        {
            var argument = tokens[i];
            if (!IsSwitch(argument))
            {
                // The first positional argument is the script; whatever follows is its arguments.
                return targets.Contains(NormalizePath(argument));
            }

            var name = argument.TrimStart('-', '/');
            if (name.Equals("file", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("f", StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < tokens.Count && targets.Contains(NormalizePath(tokens[i + 1]));
            }

            if (PowerShellCommandSwitches.Contains(name))
            {
                return false;
            }

            if (PowerShellValueSwitches.Contains(name))
            {
                i++;
            }
        }

        return false;
    }

    // True when the command line is a cmd shell whose /c (or /k) target is one of the batch file paths.
    public static bool RunsCmdScript(string? commandLine, IEnumerable<string> scriptPaths)
    {
        var targets = NormalizeCandidates(scriptPaths);
        if (targets.Count == 0 || string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        var rest = SkipExecutable(commandLine);
        while (true)
        {
            rest = rest.TrimStart();
            if (rest.Length == 0)
            {
                return false;
            }

            var end = IndexOfWhitespace(rest);
            var token = end < 0 ? rest : rest[..end];
            var remainder = end < 0 ? "" : rest[end..];
            if (token.Equals("/c", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("/k", StringComparison.OrdinalIgnoreCase))
            {
                return targets.Contains(NormalizePath(ReadCmdProgram(remainder)));
            }

            if (!token.StartsWith('/'))
            {
                return false;
            }

            rest = remainder;
        }
    }

    // What cmd runs for `/c <command>`: with the outer quote pair removed from a `""program" arguments"` command
    // (cmd strips the first and last quote), the program is the quoted string or the text up to the first whitespace.
    private static string ReadCmdProgram(string command)
    {
        command = command.Trim();
        if (command.Length >= 3 && command[0] == '"' && command[1] == '"' && command[^1] == '"')
        {
            command = command[1..^1];
        }

        if (command.StartsWith('"'))
        {
            var close = command.IndexOf('"', 1);
            return close < 0 ? command[1..] : command[1..close];
        }

        var end = IndexOfWhitespace(command);
        return end < 0 ? command : command[..end];
    }

    private static string SkipExecutable(string commandLine)
    {
        var text = commandLine.TrimStart();
        if (text.StartsWith('"'))
        {
            var close = text.IndexOf('"', 1);
            return close < 0 ? "" : text[(close + 1)..];
        }

        var end = IndexOfWhitespace(text);
        return end < 0 ? "" : text[end..];
    }

    private static int IndexOfWhitespace(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsSwitch(string argument)
    {
        if (argument.StartsWith('-'))
        {
            return true;
        }

        return argument.StartsWith('/') && argument.IndexOfAny(['/', '\\'], 1) < 0;
    }

    // Splits like the C runtime: arguments are separated by whitespace outside double quotes, and the quotes
    // themselves are removed. The first token is the executable.
    private static List<string> Tokenize(string? commandLine)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return tokens;
        }

        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;
        foreach (var character in commandLine)
        {
            if (character == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
            }
            else if (char.IsWhiteSpace(character) && !inQuotes)
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
            }
            else
            {
                current.Append(character);
                hasToken = true;
            }
        }

        if (hasToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static HashSet<string> NormalizeCandidates(IEnumerable<string> paths)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path.Trim()))
            {
                continue;
            }

            try
            {
                result.Add(NormalizePath(Path.GetFullPath(path.Trim())));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // A path that cannot be normalized cannot be matched.
            }
        }

        return result;
    }

    // Either slash, repeated separators, `.` segments and `..` segments all spell the same file; only the
    // normalized spelling is compared. 8.3 short names are not expanded.
    internal static string NormalizePath(string path)
    {
        var normalized = path.Trim().Replace('/', '\\');
        normalized = RepeatedSeparators.Replace(normalized, "\\");
        for (var i = 0; i < 64; i++)
        {
            var reduced = CurrentDirectorySegment.Replace(normalized, "");
            reduced = ParentDirectorySegment.Replace(reduced, "");
            if (reduced == normalized)
            {
                break;
            }

            normalized = reduced;
        }

        return normalized;
    }
}
