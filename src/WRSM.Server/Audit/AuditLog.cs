using System.Text.Json;

namespace WRSM.Server.Audit;

public sealed class AuditLog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public const long DefaultMaxFileBytes = 5 * 1024 * 1024;

    // Full files kept next to the current one as audit.1.jsonl (newest) to audit.5.jsonl (oldest).
    public const int ArchivedFiles = 5;

    private readonly string _path;
    private readonly long _maxFileBytes;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AuditLog(string path, long maxFileBytes = DefaultMaxFileBytes)
    {
        _path = path;
        _maxFileBytes = maxFileBytes;
    }

    // Raised after an entry has been written. Handlers must not block: they run on the caller's thread.
    public event Action<AuditEntry>? Appended;

    public async Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var line = JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            RotateIfFull();
            await File.AppendAllTextAsync(_path, line, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            Appended?.Invoke(entry);
        }
        catch (Exception)
        {
            // The entry is on disk; a failing listener must not fail the action that was audited.
        }
    }

    public async Task<IReadOnlyList<AuditEntry>> ReadRecentAsync(int count, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var entries = new List<AuditEntry>();
            for (var index = 0; index <= ArchivedFiles && entries.Count < count; index++)
            {
                var path = index == 0 ? _path : ArchivePath(index);
                if (!File.Exists(path))
                {
                    continue;
                }

                var lines = await File.ReadAllLinesAsync(path, cancellationToken);
                entries.AddRange(lines
                    .Reverse()
                    .Select(DeserializeEntryOrNull)
                    .Where(entry => entry is not null)
                    .Cast<AuditEntry>()
                    .Take(count - entries.Count));
            }

            return entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    private string ArchivePath(int index)
    {
        return Path.ChangeExtension(_path, $".{index}{Path.GetExtension(_path)}");
    }

    // A rotation that fails (an archive is open in an editor) leaves the current file in use: an oversized log is better
    // than a lost entry.
    private void RotateIfFull()
    {
        try
        {
            var current = new FileInfo(_path);
            if (!current.Exists || current.Length < _maxFileBytes)
            {
                return;
            }

            File.Delete(ArchivePath(ArchivedFiles));
            for (var index = ArchivedFiles - 1; index >= 1; index--)
            {
                if (File.Exists(ArchivePath(index)))
                {
                    File.Move(ArchivePath(index), ArchivePath(index + 1));
                }
            }

            File.Move(_path, ArchivePath(1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static AuditEntry? DeserializeEntryOrNull(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            if (!HasRequiredProperties(document.RootElement))
            {
                return null;
            }

            var entry = JsonSerializer.Deserialize<AuditEntry>(line, JsonOptions);
            return IsValidEntry(entry) ? entry : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasRequiredProperties(JsonElement root)
    {
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("timestamp", out _)
            && root.TryGetProperty("admin", out _)
            && root.TryGetProperty("action", out _)
            && root.TryGetProperty("target", out _)
            && root.TryGetProperty("success", out _)
            && root.TryGetProperty("message", out _)
            && root.TryGetProperty("durationMs", out _);
    }

    private static bool IsValidEntry(AuditEntry? entry)
    {
        return entry is not null
            && !string.IsNullOrWhiteSpace(entry.Admin)
            && !string.IsNullOrWhiteSpace(entry.Action)
            && !string.IsNullOrWhiteSpace(entry.Target)
            && !string.IsNullOrWhiteSpace(entry.Message)
            && entry.DurationMs >= 0;
    }
}
