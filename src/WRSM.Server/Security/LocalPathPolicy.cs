using System;

namespace WRSM.Server.Security;

public static class LocalPathPolicy
{
    public static bool TryNormalizeLocalDirectoryPath(
        string value,
        string name,
        bool allowEmpty,
        out string path,
        out string error)
    {
        if (!TryNormalizeLocalPath(value, name, allowEmpty, out path, out error))
        {
            return false;
        }

        // A drive root such as C:\ must keep its separator: "C:" means "the current directory of drive C".
        path = Path.TrimEndingDirectorySeparator(path);
        return true;
    }

    /// <summary>
    /// Validates a directory path that WRSM will read or write and returns it in full, normalized form without a
    /// trailing separator (a drive root keeps its separator). The path must be absolute, local and plain: UNC
    /// shares, device and extended-length paths (\\?\, \\.\, \??\), alternate data streams, reserved device
    /// names, wildcards and any symbolic link or junction on the path are rejected. The directory does not have
    /// to exist yet.
    /// </summary>
    public static bool TryNormalizeLocalDirectory(string path, out string normalized, out string error)
    {
        normalized = "";
        if (!TryNormalizeLocalPath(path ?? "", "Path", allowEmpty: false, out var fullPath, out error))
        {
            return false;
        }

        fullPath = Path.TrimEndingDirectorySeparator(fullPath);
        if (!TryEnsureNoReparsePoint(fullPath, "Path", out error))
        {
            return false;
        }

        normalized = fullPath;
        return true;
    }

    public static bool TryNormalizeSteamCmdPath(
        string value,
        string name,
        bool allowEmpty,
        out string path,
        out string error)
    {
        if (!TryNormalizeLocalPath(value, name, allowEmpty, out path, out error))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        if (!Path.GetFileName(path).Equals("steamcmd.exe", StringComparison.OrdinalIgnoreCase))
        {
            error = $"{name} must point to steamcmd.exe.";
            path = "";
            return false;
        }

        // The configured SteamCMD binary is executed, so a symlink or junction anywhere on the path could
        // redirect the launch to an arbitrary executable after the path was validated.
        if (!TryEnsureNoReparsePoint(path, name, out error))
        {
            path = "";
            return false;
        }

        return true;
    }

    public static bool TryNormalizePowerShellScriptPath(
        string value,
        string name,
        bool allowEmpty,
        out string path,
        out string error)
    {
        if (!TryNormalizeLocalPath(value, name, allowEmpty, out path, out error))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        if (!Path.GetExtension(path).Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            error = $"{name} must point to a local .ps1 script.";
            path = "";
            return false;
        }

        return true;
    }

    public static bool IsLocalSteamCmdPath(string path)
    {
        return TryNormalizeSteamCmdPath(path, "SteamCMD path", allowEmpty: false, out _, out _);
    }

    public static bool IsLocalPowerShellScriptPath(string path)
    {
        return TryNormalizePowerShellScriptPath(path, "backup script", allowEmpty: false, out _, out _);
    }

    private static bool TryNormalizeLocalPath(
        string value,
        string name,
        bool allowEmpty,
        out string path,
        out string error)
    {
        path = "";
        error = "";
        var trimmed = value.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            if (allowEmpty)
            {
                return true;
            }

            error = $"{name} cannot be empty.";
            return false;
        }

        if (trimmed.Any(char.IsControl))
        {
            error = $"{name} cannot contain control characters.";
            return false;
        }

        if (IsNetworkOrUriPath(trimmed))
        {
            error = $"{name} must be a local path.";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            error = $"{name} must be an absolute local path.";
            return false;
        }

        if (OperatingSystem.IsWindows() && !TryValidateWindowsPathSyntax(trimmed, name, out error))
        {
            return false;
        }

        try
        {
            path = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"{name} is not a valid path.";
            return false;
        }

        if (IsNetworkOrUriPath(path))
        {
            path = "";
            error = $"{name} must be a local path.";
            return false;
        }

        if (OperatingSystem.IsWindows() && HasReservedDeviceName(path))
        {
            path = "";
            error = $"{name} cannot use a reserved device name.";
            return false;
        }

        return true;
    }

    // Path.IsPathFullyQualified accepts forms that are not plain drive paths: "\??\C:\x" is an NT device path, and
    // a colon after the drive letter selects an NTFS alternate data stream ("C:\dir:stream") instead of a folder.
    private static bool TryValidateWindowsPathSyntax(string trimmed, string name, out string error)
    {
        error = "";
        if (trimmed.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            error = $"{name} must be a local path.";
            return false;
        }

        if (trimmed.IndexOfAny(['"', '<', '>', '|', '*', '?']) >= 0)
        {
            error = $"{name} contains characters that are not valid in a path.";
            return false;
        }

        var hasDrivePrefix = trimmed.Length > 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':';
        if (!hasDrivePrefix || trimmed.IndexOf(':', 2) >= 0)
        {
            error = $"{name} must be a plain drive path without alternate data streams.";
            return false;
        }

        return true;
    }

    // CON, NUL, COM1 and friends name devices in every directory ("C:\x\NUL.txt" opens the NUL device).
    private static bool HasReservedDeviceName(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath) ?? "";
        foreach (var segment in fullPath[root.Length..].Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var stem = segment.Split('.', 2)[0].TrimEnd(' ');
            if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
                (stem.Length == 4 &&
                 (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                  stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                 (char.IsAsciiDigit(stem[3]) || stem[3] is '\u00B9' or '\u00B2' or '\u00B3')))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryEnsureNoReparsePoint(string fullPath, string name, out string error)
    {
        error = "";
        for (var current = fullPath; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Not created yet; only components that exist on disk can be links.
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                error = $"{name} could not be inspected for symbolic links or junctions.";
                return false;
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                error = $"{name} cannot be, or be inside, a symbolic link or junction.";
                return false;
            }
        }

        return true;
    }

    private static bool IsNetworkOrUriPath(string path)
    {
        return path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            path.Contains("://", StringComparison.Ordinal);
    }
}
