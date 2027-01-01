using System.Globalization;
using System.Text;
using System.Text.Json;
using WRSM.Server.Config;

namespace WRSM.Server.WindrosePlus;

public sealed record PlayerActivity(DateTimeOffset Timestamp, string Name, bool Joined);

// LeftAt is null while the player is still connected.
public sealed record PlayerSession(string Name, DateTimeOffset JoinedAt, DateTimeOffset? LeftAt, long DurationSeconds);

public sealed record PlayerHistoryEntry(
    string Name,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    int Sessions,
    long TotalSeconds,
    bool Online);

// Available is false when WindrosePlus has written no activity log for the selected server.
public sealed record PlayerHistory(
    bool Available,
    int Days,
    IReadOnlyList<PlayerHistoryEntry> Players,
    IReadOnlyList<PlayerSession> Sessions);

// Joins, leaves and play time from the WindrosePlus activity log (windrose_plus_data\logs\YYYY-MM-DD.log, one JSON object
// per line). The files are append-only, so each is read once and then only from where the last read stopped.
public sealed class PlayerHistoryService
{
    public const int HistoryDays = 30;
    public const int MaxSessions = 200;

    // WindrosePlus logs a heartbeat every five minutes. A log that has been quiet for longer belongs to a server that is
    // gone, however it went, so nobody in it is still online.
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(11);

    private readonly WrsmConfig _config;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, LogCursor> _cursors = new(StringComparer.OrdinalIgnoreCase);
    private string _cursorDirectory = "";

    public PlayerHistoryService(WrsmConfig config, TimeProvider? timeProvider = null)
    {
        _config = config;
        _time = timeProvider ?? TimeProvider.System;
    }

    public PlayerHistory Read()
    {
        var events = ReadEvents(out var available);
        var now = _time.GetUtcNow();
        var open = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        var sessions = new List<PlayerSession>();
        string? serverRun = null;
        var lastAlive = DateTimeOffset.MinValue;

        foreach (var entry in events)
        {
            // A new server run means the previous one ended, with or without leave lines (a crash writes none).
            if (serverRun is not null && !string.Equals(serverRun, entry.ServerRun, StringComparison.Ordinal))
            {
                CloseAll(open, sessions, lastAlive);
            }

            serverRun = entry.ServerRun;
            lastAlive = entry.LastAlive;
            if (entry.Name is null)
            {
                continue;
            }

            if (entry.Joined)
            {
                open.TryAdd(entry.Name, entry.Timestamp);
            }
            else if (open.Remove(entry.Name, out var joinedAt))
            {
                sessions.Add(CreateSession(entry.Name, joinedAt, entry.Timestamp));
            }
        }

        if (now - lastAlive > SilenceLimit)
        {
            CloseAll(open, sessions, lastAlive);
        }

        sessions.AddRange(open.Select(pair =>
            new PlayerSession(pair.Key, pair.Value, null, Math.Max(0, (long)(now - pair.Value).TotalSeconds))));

        var players = sessions
            .GroupBy(static session => session.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new PlayerHistoryEntry(
                group.Last().Name,
                group.Min(static session => session.JoinedAt),
                group.Max(session => session.LeftAt ?? now),
                group.Count(),
                group.Sum(static session => session.DurationSeconds),
                group.Any(static session => session.LeftAt is null)))
            .OrderByDescending(static player => player.LastSeen)
            .ThenBy(static player => player.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new PlayerHistory(
            available,
            HistoryDays,
            players,
            sessions.OrderByDescending(static session => session.JoinedAt).Take(MaxSessions).ToArray());
    }

    public IReadOnlyList<PlayerActivity> ReadActivityAfter(DateTimeOffset since)
    {
        return ReadEvents(out _)
            .Where(entry => entry.Name is not null && entry.Timestamp > since)
            .Select(static entry => new PlayerActivity(entry.Timestamp, entry.Name!, entry.Joined))
            .ToArray();
    }

    private static void CloseAll(Dictionary<string, DateTimeOffset> open, List<PlayerSession> sessions, DateTimeOffset at)
    {
        sessions.AddRange(open.Select(pair => CreateSession(pair.Key, pair.Value, at)));
        open.Clear();
    }

    private static PlayerSession CreateSession(string name, DateTimeOffset joinedAt, DateTimeOffset leftAt)
    {
        var end = leftAt < joinedAt ? joinedAt : leftAt;
        return new PlayerSession(name, joinedAt, end, (long)(end - joinedAt).TotalSeconds);
    }

    private IReadOnlyList<LogEvent> ReadEvents(out bool available)
    {
        available = false;
        var gameDirectory = _config.Operations.GameDirectory;
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return [];
        }

        lock (_gate)
        {
            var dataDirectory = Path.Combine(gameDirectory, "windrose_plus_data");
            if (!string.Equals(_cursorDirectory, dataDirectory, StringComparison.OrdinalIgnoreCase))
            {
                _cursors.Clear();
                _cursorDirectory = dataDirectory;
            }

            var files = FindLogs(dataDirectory);
            available = files.Count > 0;
            foreach (var stale in _cursors.Keys.Except(files, StringComparer.OrdinalIgnoreCase).ToArray())
            {
                _cursors.Remove(stale);
            }

            var events = new List<LogEvent>();
            foreach (var file in files)
            {
                if (!_cursors.TryGetValue(file, out var cursor))
                {
                    cursor = new LogCursor();
                    _cursors[file] = cursor;
                }

                cursor.ReadNew(file);
                events.AddRange(cursor.Snapshot());
            }

            return events;
        }
    }

    // Oldest first. WindrosePlus writes to logs\, or to its data folder when that subfolder is missing.
    private IReadOnlyList<string> FindLogs(string dataDirectory)
    {
        var oldest = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime).AddDays(-HistoryDays);
        return new[] { Path.Combine(dataDirectory, "logs"), dataDirectory }
            .Where(Directory.Exists)
            .SelectMany(static directory => Directory.EnumerateFiles(directory, "*.log"))
            .Select(static path => (Path: path, Day: ReadDay(path)))
            .Where(file => file.Day >= oldest)
            .OrderBy(static file => file.Day)
            .Select(static file => file.Path)
            .ToArray();
    }

    private static DateOnly? ReadDay(string path)
    {
        return DateOnly.TryParseExact(
            Path.GetFileNameWithoutExtension(path),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var day)
            ? day
            : null;
    }

    // Name is null for an entry that only says the server run was alive. LastAlive is the newest line of that run read so far
    // at this point of the file.
    private sealed record LogEvent(DateTimeOffset Timestamp, string ServerRun, string? Name, bool Joined, DateTimeOffset LastAlive);

    private sealed class LogCursor
    {
        private readonly List<LogEvent> _events = [];
        private long _position;
        private LogEvent? _alive;

        public IEnumerable<LogEvent> Snapshot()
        {
            return _alive is null ? _events : _events.Append(_alive);
        }

        public void ReadNew(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < _position)
                {
                    _events.Clear();
                    _alive = null;
                    _position = 0;
                }

                if (stream.Length == _position)
                {
                    return;
                }

                stream.Seek(_position, SeekOrigin.Begin);
                var pending = new List<byte>();
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    var start = 0;
                    for (var index = 0; index < read; index++)
                    {
                        if (buffer[index] != (byte)'\n')
                        {
                            continue;
                        }

                        pending.AddRange(buffer.AsSpan(start, index - start));
                        // Only complete lines are consumed; a line still being written is read again next time.
                        _position += pending.Count + 1;
                        AddLine(Encoding.UTF8.GetString(pending.ToArray()));
                        pending.Clear();
                        start = index + 1;
                    }

                    pending.AddRange(buffer.AsSpan(start, read - start));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The file is read again from the same position on the next call.
            }
        }

        private void AddLine(string line)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("ts", out var ts) ||
                    ts.ValueKind != JsonValueKind.String ||
                    !DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
                {
                    return;
                }

                var run = ReadString(root, "sid") ?? "";
                var kind = ReadString(root, "ev");
                if (_alive is not null && _alive.ServerRun != run)
                {
                    _events.Add(_alive);
                }

                _alive = new LogEvent(timestamp, run, null, false, timestamp);
                if (kind is not ("player.join" or "player.leave") ||
                    !root.TryGetProperty("payload", out var payload) ||
                    payload.ValueKind != JsonValueKind.Object ||
                    ReadString(payload, "name") is not { } name ||
                    string.IsNullOrWhiteSpace(name))
                {
                    return;
                }

                _events.Add(new LogEvent(timestamp, run, name.Trim(), kind == "player.join", timestamp));
            }
            catch (JsonException)
            {
            }
        }

        private static string? ReadString(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
    }
}
