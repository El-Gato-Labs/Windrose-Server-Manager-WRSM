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

        path = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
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

        return true;
    }

    private static bool IsNetworkOrUriPath(string path)
    {
        return path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal) ||
            path.Contains("://", StringComparison.Ordinal);
    }
}
