using System.IO.Compression;

namespace WRSM.Server.Backups;

public static class BackupArchive
{
    private static readonly DateTimeOffset ZipMinTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ZipMaxTime = new(2107, 12, 31, 23, 59, 58, TimeSpan.Zero);

    // Writes the whole backup folder as a zip. The destination does not need to be seekable, so it can be an HTTP
    // response body. Entry names are paths relative to the backup folder with forward slashes.
    public static void WriteZip(Stream destination, string backupDirectory, CancellationToken cancellationToken)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupDirectory));
        using var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entryName = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
            entry.LastWriteTime = Clamp(File.GetLastWriteTimeUtc(file));
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var output = entry.Open();
            input.CopyTo(output);
        }
    }

    private static DateTimeOffset Clamp(DateTime utc)
    {
        var value = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        return value < ZipMinTime ? ZipMinTime : value > ZipMaxTime ? ZipMaxTime : value;
    }
}
