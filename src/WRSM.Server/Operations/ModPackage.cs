using System.IO.Compression;

namespace WRSM.Server.Operations;

// The mod files found in an upload, unpacked into a staging folder. Each mod is a .pak with its optional .ucas/.utoc pair.
public static class ModPackage
{
    public const long MaxUploadBytes = 2L * 1024 * 1024 * 1024;
    private const long MaxUnpackedBytes = 8L * 1024 * 1024 * 1024;
    private const int MaxFiles = 200;
    private static readonly string[] ModExtensions = [".pak", ".ucas", ".utoc"];

    public static bool IsSupportedUpload(string fileName)
    {
        return HasExtension(fileName, ".pak") || HasExtension(fileName, ".zip");
    }

    // Fills stagingDirectory with the mod files of a .zip, or checks the single .pak already there. Returns the file names, or
    // throws InvalidDataException with a message for the admin.
    public static async Task<IReadOnlyList<string>> UnpackAsync(
        string uploadPath,
        string originalFileName,
        string stagingDirectory,
        CancellationToken cancellationToken)
    {
        if (new FileInfo(uploadPath).Length == 0)
        {
            throw new InvalidDataException("The uploaded file is empty.");
        }

        if (HasExtension(originalFileName, ".pak"))
        {
            File.Move(uploadPath, Path.Combine(stagingDirectory, originalFileName));
            return [originalFileName];
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long unpacked = 0;
        using (var archive = OpenArchive(uploadPath))
        {
            foreach (var entry in archive.Entries)
            {
                // Only the bare file name is used, so a path inside the archive can never leave the staging folder.
                var name = entry.FullName.Replace('\\', '/').Split('/')[^1];
                if (!ModExtensions.Any(extension => HasExtension(name, extension)))
                {
                    continue;
                }

                if (!IsSafeFileName(name))
                {
                    throw new InvalidDataException($"The archive contains a file with an unusable name: {name}");
                }

                if (!names.Add(name))
                {
                    throw new InvalidDataException($"The archive contains {name} more than once. Install the variant you want on its own.");
                }

                if (names.Count > MaxFiles)
                {
                    throw new InvalidDataException($"The archive contains more than {MaxFiles} mod files.");
                }

                unpacked = await ExtractAsync(entry, Path.Combine(stagingDirectory, name), unpacked, cancellationToken);
            }
        }

        File.Delete(uploadPath);
        if (!names.Any(static name => HasExtension(name, ".pak")))
        {
            throw new InvalidDataException("The archive contains no .pak mod. Script mods for UE4SS or WindrosePlus have to be installed by hand.");
        }

        RequireCompleteMods(names);
        return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool IsSafeFileName(string name)
    {
        return name.Length is > 4 and <= 200 &&
            name == name.Trim() &&
            Path.GetFileName(name) == name &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    private static ZipArchive OpenArchive(string path)
    {
        try
        {
            return ZipFile.OpenRead(path);
        }
        catch (InvalidDataException)
        {
            throw new InvalidDataException("The file is not a readable .zip archive.");
        }
    }

    // Counts what is actually written: the sizes in a zip header are only a claim.
    private static async Task<long> ExtractAsync(ZipArchiveEntry entry, string path, long unpacked, CancellationToken cancellationToken)
    {
        await using var source = entry.Open();
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            unpacked += read;
            if (unpacked > MaxUnpackedBytes)
            {
                throw new InvalidDataException("The archive is too large when unpacked.");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return unpacked;
    }

    // .ucas and .utoc only work together and next to their .pak; the game fails to start on half a set.
    private static void RequireCompleteMods(HashSet<string> names)
    {
        foreach (var name in names.Where(static name => !HasExtension(name, ".pak")))
        {
            var baseName = Path.GetFileNameWithoutExtension(name);
            var missing = ModExtensions.Select(extension => baseName + extension).FirstOrDefault(part => !names.Contains(part));
            if (missing is not null)
            {
                throw new InvalidDataException($"The archive contains {name} but not {missing}.");
            }
        }
    }

    private static bool HasExtension(string name, string extension)
    {
        return name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }
}
