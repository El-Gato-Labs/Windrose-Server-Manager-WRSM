using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WRSM.Server.Api;
using WRSM.Server.Audit;
using WRSM.Server.Config;
using WRSM.Server.Operations;
using WRSM.Server.Updates;

namespace WRSM.Server.Diagnostics;

// One ZIP with what a bug report needs. It is meant to be handed to someone else, so passwords, the webhook URL, folder
// paths, IP addresses, the invite code and Steam ids are taken out of every file in it.
public sealed partial class DiagnosticsBundle
{
    private const int AuditEntries = 500;
    private const int MaxLogBytes = 1024 * 1024;
    private const int WrsmLogDays = 3;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly WrsmConfig _config;
    private readonly AuditLog _audit;
    private readonly ServerOperationStore _operations;
    private readonly CapabilityService _capabilities;
    private readonly UpdateCheckService _updates;
    private readonly WrsmPaths _paths;

    public DiagnosticsBundle(
        WrsmConfig config,
        AuditLog audit,
        ServerOperationStore operations,
        CapabilityService capabilities,
        UpdateCheckService updates,
        WrsmPaths paths)
    {
        _config = config;
        _audit = audit;
        _operations = operations;
        _capabilities = capabilities;
        _updates = updates;
        _paths = paths;
    }

    public async Task<byte[]> CreateAsync(CancellationToken cancellationToken)
    {
        var secrets = CollectSecrets();
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var state = _operations.GetState();
            Add(archive, "summary.json", secrets, JsonSerializer.Serialize(new
            {
                createdAt = DateTimeOffset.UtcNow,
                wrsmVersion = WrsmVersion.Current,
                os = RuntimeInformation.OSDescription,
                runtime = RuntimeInformation.FrameworkDescription,
                hostTimeZone = TimeZoneInfo.Local.Id,
                game = state.Game.State.ToString(),
                windrosePlusDashboard = state.WindrosePlusDashboard.State.ToString(),
                autoRestart = state.WatchdogMode.ToString(),
                state.MaintenanceMode,
                managedServers = _config.Servers.Count,
                watchdog = _config.Operations.Watchdog,
                scheduledRestart = _config.Operations.ScheduledRestart,
                backups = new
                {
                    _config.Backups.HourlyEnabled,
                    _config.Backups.DailyEnabled,
                    _config.Backups.HourlyKeep,
                    _config.Backups.DailyKeep,
                    _config.Backups.SafetyKeep
                },
                alertsEnabled = _config.Alerts.Enabled,
                updates = _updates.GetStatus(),
                capabilities = await _capabilities.GetCapabilitiesAsync(cancellationToken)
            }, JsonOptions));
            Add(archive, "operations.log", secrets, string.Join(Environment.NewLine, state.OperationLog));

            var audit = await _audit.ReadRecentAsync(AuditEntries, cancellationToken);
            Add(archive, "audit.jsonl", secrets, string.Join(
                Environment.NewLine,
                audit.Select(entry => JsonSerializer.Serialize(
                    entry with { Target = LogResponseSanitizer.SanitizeText(entry.Target), Message = LogResponseSanitizer.SanitizeText(entry.Message) },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)))));

            if (Directory.Exists(_paths.LogDirectory))
            {
                foreach (var log in Directory.EnumerateFiles(_paths.LogDirectory, "wrsm-*.log").OrderDescending(StringComparer.Ordinal).Take(WrsmLogDays))
                {
                    Add(archive, "wrsm-logs/" + Path.GetFileName(log), secrets, ReadTail(log));
                }
            }

            if (!string.IsNullOrWhiteSpace(_config.Operations.GameDirectory))
            {
                Add(archive, "R5.log", secrets, ReadTail(ConsoleLogSources.ResolveGameLog(_config.Operations.GameDirectory)));
            }
        }

        return buffer.ToArray();
    }

    internal static string Redact(string text, IReadOnlyList<string> secrets)
    {
        foreach (var secret in secrets)
        {
            text = text.Replace(secret, "[redacted]", StringComparison.OrdinalIgnoreCase);
        }

        text = SteamIdPattern().Replace(text, "[steam id]");
        text = IpAddressPattern().Replace(text, "[ip]");
        return string.Join('\n', text.Split('\n').Select(LogResponseSanitizer.SanitizeText));
    }

    private static void Add(ZipArchive archive, string name, IReadOnlyList<string> secrets, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(Redact(content, secrets));
    }

    private static string ReadTail(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(-Math.Min(stream.Length, MaxLogBytes), SeekOrigin.End);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Not available: {ex.GetType().Name}";
        }
    }

    private IReadOnlyList<string> CollectSecrets()
    {
        var secrets = new List<string?> { _config.WindrosePlus.RconPassword, _config.Alerts.WebhookUrl, _config.Auth.PasswordHash };
        secrets.AddRange(_config.Servers.Select(static server => server.RconPassword));
        try
        {
            var path = Path.Combine(_config.Operations.GameDirectory, "R5", "ServerDescription.json");
            if (File.Exists(path))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.TryGetProperty("ServerDescription_Persistent", out var description))
                {
                    foreach (var name in new[] { "Password", "InviteCode" })
                    {
                        if (description.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                        {
                            secrets.Add(value.GetString());
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // The server password cannot be recognised then; the pattern rules below still apply.
        }

        // Longest first, so a secret that contains another one is replaced whole. Very short values would blank ordinary text.
        return secrets
            .Where(static secret => secret is { Length: >= 4 })
            .Select(static secret => secret!)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(static secret => secret.Length)
            .ToArray();
    }

    [GeneratedRegex(@"\b7656\d{13}\b", RegexOptions.CultureInvariant)]
    private static partial Regex SteamIdPattern();

    // Loopback and 0.x.x.x stay: neither identifies anyone, and Windrose versions look like 0.10.0.6.
    [GeneratedRegex(@"(?<![\d.])(?!(?:0|127)\.)(?:\d{1,3}\.){3}\d{1,3}(?!\.?\d)", RegexOptions.CultureInvariant)]
    private static partial Regex IpAddressPattern();
}

// Where WRSM keeps its own data, next to the executable.
public sealed record WrsmPaths(string DataDirectory)
{
    public static WrsmPaths Default { get; } = new(Path.Combine(AppContext.BaseDirectory, "wrsm_data"));

    public string LogDirectory => Path.Combine(DataDirectory, "logs");
}
