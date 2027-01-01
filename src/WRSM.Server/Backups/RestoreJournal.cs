using System.Text.Json;
using System.Text.Json.Serialization;

namespace WRSM.Server.Backups;

internal enum RestoreJournalPhase
{
    // Live items are being moved aside and the staged copies moved into place. Recovery rolls this back.
    Swapping,

    // Every item was swapped and the replaced copies are being deleted. Recovery finishes the deletion.
    Committing
}

// Paths are relative to the install folder and use forward slashes. HadLive records whether the install already had
// the item before the restore, so a rollback knows whether a restored copy with nothing to put back is leftover to
// remove (false) or the user's own data to keep (true).
internal sealed record RestoreJournalUnit(
    string Label,
    string Live,
    string Staged,
    string Replaced,
    bool IsFile,
    bool HadLive = true);

internal sealed record RestoreJournal(
    int Version,
    string BackupId,
    DateTimeOffset StartedAt,
    RestoreJournalPhase Phase,
    IReadOnlyList<RestoreJournalUnit> Units)
{
    public const int CurrentVersion = 1;
}

internal enum RestoreJournalReadStatus
{
    Missing,
    Valid,
    Invalid
}

internal sealed record RestoreJournalReadResult(RestoreJournalReadStatus Status, RestoreJournal? Journal, string? Problem);

// The journal lives at R5/Saved/wrsm-restore.json for exactly as long as a restore is swapping live folders.
// It is replaced atomically, so a crash never leaves a torn file: recovery sees the old version or the new one.
internal static class RestoreJournalStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string PathFor(string gameDirectory)
    {
        return Path.Combine(gameDirectory, Path.Combine(BackupLayout.RestoreJournalPath));
    }

    public static string TempPathFor(string gameDirectory)
    {
        return PathFor(gameDirectory) + ".tmp";
    }

    public static string ToRelative(string gameDirectory, string path)
    {
        return Path.GetRelativePath(gameDirectory, path).Replace(Path.DirectorySeparatorChar, '/');
    }

    public static string ToFullPath(string gameDirectory, string relative)
    {
        return Path.GetFullPath(Path.Combine(gameDirectory, relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    public static void Write(string gameDirectory, RestoreJournal journal)
    {
        var path = PathFor(gameDirectory);
        var temp = TempPathFor(gameDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(journal, JsonOptions);
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    public static RestoreJournalReadResult Read(string gameDirectory)
    {
        var path = PathFor(gameDirectory);
        if (!File.Exists(path))
        {
            return new RestoreJournalReadResult(RestoreJournalReadStatus.Missing, null, null);
        }

        try
        {
            var journal = JsonSerializer.Deserialize<RestoreJournal>(File.ReadAllText(path), JsonOptions);
            if (journal is null)
            {
                return Invalid("it is empty");
            }

            var problem = Validate(gameDirectory, journal);
            return problem is null
                ? new RestoreJournalReadResult(RestoreJournalReadStatus.Valid, journal, null)
                : Invalid(problem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return Invalid(ex.Message);
        }
    }

    public static void Delete(string gameDirectory)
    {
        File.Delete(PathFor(gameDirectory));
        File.Delete(TempPathFor(gameDirectory));
    }

    private static RestoreJournalReadResult Invalid(string problem)
    {
        return new RestoreJournalReadResult(RestoreJournalReadStatus.Invalid, null, problem);
    }

    // A journal is trusted only when every unit names a known restore target and the staged and replaced names
    // are the exact siblings the restore would have created. A damaged or edited file can therefore never point
    // recovery at anything outside the items a restore swaps.
    private static string? Validate(string gameDirectory, RestoreJournal journal)
    {
        if (journal.Version != RestoreJournal.CurrentVersion)
        {
            return $"it has unsupported version {journal.Version}";
        }

        if (!Enum.IsDefined(journal.Phase))
        {
            return "it has an unknown phase";
        }

        if (journal.Units is null || journal.Units.Count == 0)
        {
            return "it lists no items";
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var unit in journal.Units)
        {
            if (unit is null || unit.Live is null || unit.Staged is null || unit.Replaced is null)
            {
                return "it has an incomplete item";
            }

            var target = BackupLayout.RestoreTargets.FirstOrDefault(candidate =>
                string.Equals(string.Join('/', candidate.Segments), unit.Live, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                return $"it names '{unit.Live}', which a restore never swaps";
            }

            if (target.IsFile != unit.IsFile)
            {
                return $"it describes '{unit.Live}' as the wrong kind of item";
            }

            var live = ToFullPath(gameDirectory, unit.Live);
            var staged = ToFullPath(gameDirectory, unit.Staged);
            var replaced = ToFullPath(gameDirectory, unit.Replaced);
            var parent = Path.GetDirectoryName(live);
            var liveName = Path.GetFileName(live);
            if (!string.Equals(Path.GetDirectoryName(staged), parent, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(replaced), parent, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(staged), liveName + BackupLayout.RestoringSuffix, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(replaced).StartsWith(liveName + BackupLayout.ReplacedMarker, StringComparison.OrdinalIgnoreCase))
            {
                return $"its staged or replaced names for '{unit.Live}' are not the ones a restore creates";
            }

            if (!seen.Add(unit.Live))
            {
                return $"it lists '{unit.Live}' twice";
            }
        }

        return null;
    }
}
