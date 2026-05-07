using System.Text.Json;

namespace WRSM.Server.Audit;

public sealed class AuditLog
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AuditLog(string path)
    {
        _path = path;
    }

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
            await File.AppendAllTextAsync(_path, line, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AuditEntry>> ReadRecentAsync(int count, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(_path))
            {
                return Array.Empty<AuditEntry>();
            }

            var lines = await File.ReadAllLinesAsync(_path, cancellationToken);
            return lines
                .Reverse()
                .Select(DeserializeEntryOrNull)
                .Where(entry => entry is not null)
                .Cast<AuditEntry>()
                .Take(count)
                .ToArray();
        }
        finally
        {
            _gate.Release();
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
