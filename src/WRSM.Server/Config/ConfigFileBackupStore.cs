using System.Globalization;

namespace WRSM.Server.Config;

// Keeps timestamped copies of game config files (ServerDescription.json, WorldDescription.json, ...)
// so an overwrite can always be undone. Layout: <root>/<serverId>/<fileName>.<yyyyMMdd-HHmmss-fff>.bak
public sealed class ConfigFileBackupStore
{
    public const int MaxBackupsPerFile = 20;
    public const string DefaultServerFolder = "default";

    private const string BackupExtension = ".bak";
    private const string StampFormat = "yyyyMMdd-HHmmss-fff";
    private const int MaxServerFolderLength = 64;

    private readonly SemaphoreSlim _gate = new(1, 1);

    public ConfigFileBackupStore(string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("A config backup root directory is required.", nameof(rootDirectory));
        }

        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }

    // Copies an existing file into the backup folder for the server and prunes old copies.
    // Returns the backup path, or null when the source file does not exist.
    // Throws IOException / UnauthorizedAccessException when the copy cannot be made; callers must not
    // overwrite the original in that case.
    public async Task<string?> BackupAsync(string serverId, string filePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("A file path is required.", nameof(filePath));
        }

        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("The file path must name a file.", nameof(filePath));
        }

        if (!File.Exists(filePath))
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var directory = Path.Combine(RootDirectory, ToServerFolder(serverId));
            Directory.CreateDirectory(directory);

            var backupPath = await CopyAsync(filePath, directory, fileName, cancellationToken);
            Prune(directory, fileName);
            return backupPath;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Backups of one original file, newest first.
    public IReadOnlyList<string> GetBackups(string serverId, string fileName)
    {
        var directory = Path.Combine(RootDirectory, ToServerFolder(serverId));
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return ListBackups(directory, fileName).Select(static backup => backup.Path).ToArray();
    }

    private static async Task<string> CopyAsync(
        string sourcePath,
        string directory,
        string fileName,
        CancellationToken cancellationToken)
    {
        var stamp = DateTime.UtcNow;
        while (true)
        {
            var backupPath = Path.Combine(directory, CreateBackupName(fileName, stamp));
            try
            {
                await using var destination = new FileStream(
                    backupPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true);
                try
                {
                    await using var source = new FileStream(
                        sourcePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 4096,
                        useAsync: true);
                    await source.CopyToAsync(destination, cancellationToken);
                    await destination.FlushAsync(cancellationToken);
                }
                catch
                {
                    destination.Close();
                    TryDelete(backupPath);
                    throw;
                }

                return backupPath;
            }
            catch (IOException) when (File.Exists(backupPath))
            {
                // Two backups landed in the same millisecond: take the next free stamp so ordering stays monotonic.
                stamp = stamp.AddMilliseconds(1);
            }
        }
    }

    private static void Prune(string directory, string fileName)
    {
        foreach (var stale in ListBackups(directory, fileName).Skip(MaxBackupsPerFile))
        {
            // A copy that cannot be removed now (locked, read-only) is retried on the next backup;
            // the new backup is already safely written, so this must not fail the save.
            TryDelete(stale.Path);
        }
    }

    private static List<BackupEntry> ListBackups(string directory, string fileName)
    {
        var prefix = fileName + ".";
        var entries = new List<BackupEntry>();
        foreach (var path in Directory.EnumerateFiles(directory, prefix + "*" + BackupExtension, SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (name.Length <= prefix.Length + BackupExtension.Length)
            {
                continue;
            }

            var stampText = name.Substring(prefix.Length, name.Length - prefix.Length - BackupExtension.Length);
            if (!DateTime.TryParseExact(
                    stampText,
                    StampFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var stamp))
            {
                continue;
            }

            entries.Add(new BackupEntry(path, stamp));
        }

        entries.Sort(static (left, right) => right.Stamp.CompareTo(left.Stamp));
        return entries;
    }

    private static string CreateBackupName(string fileName, DateTime utcStamp)
    {
        return fileName + "." + utcStamp.ToString(StampFormat, CultureInfo.InvariantCulture) + BackupExtension;
    }

    private static string ToServerFolder(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
        {
            return DefaultServerFolder;
        }

        var characters = serverId.Trim()
            .Select(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'
                ? character
                : '_')
            .Take(MaxServerFolderLength)
            .ToArray();
        var folder = new string(characters).TrimStart('.');
        return folder.Length == 0 ? DefaultServerFolder : folder;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record BackupEntry(string Path, DateTime Stamp);
}
