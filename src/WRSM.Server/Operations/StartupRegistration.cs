using System.Runtime.Versioning;
using Microsoft.Win32;

namespace WRSM.Server.Operations;

public interface IStartupRegistration
{
    // False when this process is not the installed WRSM.Server.exe (a development run), so there is nothing to register.
    bool Supported { get; }

    bool IsEnabled();

    void SetEnabled(bool enabled);
}

// Starts WRSM when the current user signs in, through the user's own Run key. A Windows service is not an option: WRSM only
// answers the account it runs under, and the game needs a desktop session.
public sealed class WindowsStartupRegistration : IStartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WRSM";
    private const string ExecutableName = "WRSM.Server.exe";

    private readonly string? _executable = Environment.ProcessPath;

    public bool Supported => OperatingSystem.IsWindows() &&
        string.Equals(Path.GetFileName(_executable), ExecutableName, StringComparison.OrdinalIgnoreCase);

    public bool IsEnabled()
    {
        return OperatingSystem.IsWindows() && Supported && ReadRegistered();
    }

    public void SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows() || !Supported)
        {
            throw new InvalidOperationException("Starting at sign-in is only available in the installed WRSM.");
        }

        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled)
        {
            key.SetValue(ValueName, $"\"{_executable}\"", RegistryValueKind.String);
        }
        else if (ReadRegistered())
        {
            // An entry that points at another WRSM folder belongs to that one.
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    [SupportedOSPlatform("windows")]
    private bool ReadRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string command &&
            string.Equals(command.Trim().Trim('"'), _executable, StringComparison.OrdinalIgnoreCase);
    }
}
