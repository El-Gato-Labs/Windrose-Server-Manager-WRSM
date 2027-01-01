using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WRSM.Server.Backups;

// On-disk layout: <backup root>/<serverId>/<mode>/<yyyyMMdd-HHmmss-fff>. Older installs hold folders named
// <yyyyMMdd-HHmmss> (optionally with a -N counter) and <backup root>/hourly|daily|weekly/<name> folders with no server
// scope; those are "legacy" backups.
internal static class BackupLayout
{
    public const string DefaultServerId = "default";
    public const string InProgressSuffix = ".inprogress";
    public const string MetadataFileName = "backup-info.json";
    public const string FolderNameFormat = "yyyyMMdd-HHmmss-fff";

    // RocksDB keeps its database in a folder with a CURRENT pointer and at least one MANIFEST-* file.
    public const string RocksDbCurrentFileName = "CURRENT";
    public const string RocksDbManifestPrefix = "MANIFEST-";
    public const string RocksDbLockFileName = "LOCK";

    private static readonly Regex FolderTimestampPattern =
        new(@"^(?<stamp>\d{8}-\d{6})(?:-(?<millis>\d{3}))?(?:-\d{1,3})?$", RegexOptions.CultureInvariant);

    private static long _lastStampTicks;

    // A restore copies the backup next to the live item (RestoringSuffix), moves the live item aside
    // (ReplacedMarker + stamp), then moves the copy into place. The journal records that swap while it runs.
    public const string RestoringSuffix = ".wrsm-restoring";
    public const string ReplacedMarker = ".wrsm-replaced-";
    public const string RestoreJournalFileName = "wrsm-restore.json";

    public static readonly string[] ServerDescriptionPath = ["R5", "ServerDescription.json"];
    public static readonly string[] SaveProfilesPath = ["R5", "Saved", "SaveProfiles"];
    public static readonly string[] RestoreJournalPath = ["R5", "Saved", RestoreJournalFileName];
    public static readonly string[][] ModFolderPaths =
    [
        ["R5", "Content", "Paks", "~mods"],
        ["R5", "Content", "Paks", "LogicMods"],
        ["WindrosePlus", "Mods"],
        ["cpp-mods"]
    ];

    // Every install item a restore can swap. Interrupted-restore recovery only ever touches these and their
    // suffixed siblings, never anything else under the install.
    public static readonly RestoreTarget[] RestoreTargets =
    [
        new("save data", SaveProfilesPath, IsFile: false, HoldsWorld: true),
        new("ServerDescription.json", ServerDescriptionPath, IsFile: true, HoldsWorld: false),
        .. ModFolderPaths.Select(path => new RestoreTarget(string.Join('/', path), path, IsFile: false, HoldsWorld: false))
    ];

    private const int MaxServerIdLength = 64;
    private const int MaxIdLength = 200;
    private static readonly string[] LegacyModeFolders = ["hourly", "daily"];

    // Weekly backups only ever come from an external script. A server may already be called "weekly", so this name is not
    // reserved the way the two above are: its backups sit one level deeper (weekly/<mode>/<name>) and are told apart by that.
    private const string LegacyWeeklyFolder = "weekly";
    public static readonly string[] LegacyFolders = [.. LegacyModeFolders, LegacyWeeklyFolder];

    public static string ModeFolder(ManualBackupMode mode)
    {
        return mode.ToString().ToLowerInvariant();
    }

    // The instant a new backup is stamped with. Strictly increasing within the process (one millisecond apart at
    // minimum), so two backups never share a folder name even when retention has just freed the previous one.
    public static DateTimeOffset NextBackupStamp()
    {
        while (true)
        {
            var last = Interlocked.Read(ref _lastStampTicks);
            var now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond;
            var next = Math.Max(now, last + TimeSpan.TicksPerMillisecond);
            if (Interlocked.CompareExchange(ref _lastStampTicks, next, last) == last)
            {
                return new DateTimeOffset(next, TimeSpan.Zero);
            }
        }
    }

    public static string FolderName(DateTimeOffset stamp)
    {
        return stamp.UtcDateTime.ToString(FolderNameFormat, CultureInfo.InvariantCulture);
    }

    // Reads the UTC time a backup folder was named after. Used to order backups whose metadata has no CreatedAt.
    public static bool TryParseFolderTimestamp(string name, out DateTimeOffset timestamp)
    {
        timestamp = default;
        var match = FolderTimestampPattern.Match(name);
        if (!match.Success ||
            !DateTime.TryParseExact(
                match.Groups["stamp"].Value,
                "yyyyMMdd-HHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return false;
        }

        if (match.Groups["millis"].Success)
        {
            parsed = parsed.AddMilliseconds(int.Parse(match.Groups["millis"].Value, CultureInfo.InvariantCulture));
        }

        timestamp = new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Utc));
        return true;
    }

    public static bool IsRocksDbFileSet(IEnumerable<string> fileNames)
    {
        var hasCurrent = false;
        var hasManifest = false;
        foreach (var name in fileNames)
        {
            hasCurrent |= string.Equals(name, RocksDbCurrentFileName, StringComparison.OrdinalIgnoreCase);
            hasManifest |= name.StartsWith(RocksDbManifestPrefix, StringComparison.OrdinalIgnoreCase);
        }

        return hasCurrent && hasManifest;
    }

    public static bool TryParseModeFolder(string? folder, out ManualBackupMode mode)
    {
        foreach (var candidate in Enum.GetValues<ManualBackupMode>())
        {
            if (string.Equals(ModeFolder(candidate), folder, StringComparison.OrdinalIgnoreCase))
            {
                mode = candidate;
                return true;
            }
        }

        mode = default;
        return false;
    }

    public static bool IsLegacyModeFolder(string? folder)
    {
        return LegacyModeFolders.Contains(folder, StringComparer.OrdinalIgnoreCase);
    }

    public static string SanitizeServerId(string? serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
        {
            return DefaultServerId;
        }

        var builder = new StringBuilder(Math.Min(serverId.Length, MaxServerIdLength));
        foreach (var character in serverId.Trim())
        {
            if (builder.Length >= MaxServerIdLength)
            {
                break;
            }

            builder.Append(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? character : '-');
        }

        var sanitized = builder.ToString().Trim('-');
        if (sanitized.Length == 0)
        {
            return DefaultServerId;
        }

        // Legacy mode folders live directly under the backup root; a server id must never alias one.
        return IsLegacyModeFolder(sanitized) ? "srv-" + sanitized : sanitized;
    }

    public static bool IsInProgress(string name)
    {
        return name.EndsWith(InProgressSuffix, StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildId(string? serverId, string modeFolder, string name)
    {
        return serverId is null ? $"{modeFolder}/{name}" : $"{serverId}/{modeFolder}/{name}";
    }

    // Validates the shape of a client-supplied backup id. It never touches the file system.
    public static bool TryParseId(string? id, out BackupLocation location, out string error)
    {
        location = default!;
        if (string.IsNullOrWhiteSpace(id))
        {
            error = "Backup id is required.";
            return false;
        }

        if (id.Length > MaxIdLength || id.Contains('\\') || id.Contains(':') || id.Any(char.IsControl))
        {
            error = "Backup id is invalid.";
            return false;
        }

        var segments = id.Split('/');
        if (segments.Length is not (2 or 3) || segments.Any(segment => !IsSafeSegment(segment)))
        {
            error = "Backup id is invalid.";
            return false;
        }

        if (segments.Any(IsInProgress))
        {
            error = "Backup id refers to a backup that is still being written.";
            return false;
        }

        if (segments.Length == 2)
        {
            if (!LegacyFolders.Contains(segments[0], StringComparer.OrdinalIgnoreCase) ||
                (string.Equals(segments[0], LegacyWeeklyFolder, StringComparison.OrdinalIgnoreCase) && !TryParseFolderTimestamp(segments[1], out _)))
            {
                error = "Backup id is invalid.";
                return false;
            }

            location = new BackupLocation(id, null, segments[0].ToLowerInvariant(), segments[1], true);
            error = "";
            return true;
        }

        if (!TryParseModeFolder(segments[1], out _) ||
            !string.Equals(SanitizeServerId(segments[0]), segments[0], StringComparison.Ordinal))
        {
            error = "Backup id is invalid.";
            return false;
        }

        location = new BackupLocation(id, segments[0], segments[1].ToLowerInvariant(), segments[2], false);
        error = "";
        return true;
    }

    // Resolves a validated id under the backup root and proves the result cannot leave it.
    public static bool TryResolvePath(string root, BackupLocation location, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var parts = location.ServerId is null
            ? new[] { location.ModeFolder, location.Name }
            : new[] { location.ServerId, location.ModeFolder, location.Name };
        var candidate = Path.GetFullPath(Path.Combine(rootFull, Path.Combine(parts)));
        var prefix = Path.EndsInDirectorySeparator(rootFull) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }

    public static bool IsSafeSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) ||
            segment is "." or ".." ||
            segment.EndsWith('.') ||
            segment.EndsWith(' ') ||
            segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        return true;
    }
}

internal sealed record BackupLocation(string Id, string? ServerId, string ModeFolder, string Name, bool Legacy);

internal sealed record RestoreTarget(string Label, string[] Segments, bool IsFile, bool HoldsWorld);
