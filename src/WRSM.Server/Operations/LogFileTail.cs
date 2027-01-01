using System.Text;

namespace WRSM.Server.Operations;

public enum LogTailEventKind
{
    Line,
    Status
}

public readonly record struct LogTailEvent(LogTailEventKind Kind, string Text)
{
    public static LogTailEvent Line(string text) => new(LogTailEventKind.Line, text);

    public static LogTailEvent Status(string text) => new(LogTailEventKind.Status, text);
}

/// <summary>
/// Follows a log file that another process (the game server, WindrosePlus) keeps writing. Each
/// <see cref="PollAsync"/> call re-opens the file with full sharing, so the writer is never blocked and a
/// rename or delete of the log is never held up by this reader. The first poll yields the last lines of the
/// file; later polls yield only complete lines appended since the previous poll.
/// </summary>
/// <remarks>
/// Not thread-safe: one consumer drives <see cref="PollAsync"/> sequentially.
/// </remarks>
public sealed class LogFileTail
{
    public const int DefaultBacklogLines = 200;
    public const int MaxLineLength = 4000;
    public const string RestartMarker = "--- log restarted ---";

    private const int ChunkSize = 64 * 1024;
    private const int InitialBacklogWindow = 64 * 1024;
    private const int MaxBacklogBytes = 1024 * 1024;
    private const int MaxBytesPerPoll = 1024 * 1024;
    private const int FingerprintLength = 128;

    private readonly Func<string?> _resolvePath;
    private readonly string _description;
    private readonly int _backlogLines;

    private string? _followedPath;
    private string? _lastFollowedPath;
    private long _position;
    private bool _discarding;
    private byte[] _fingerprint = [];
    private DateTime _creationTimeUtc;
    private string? _lastConditionStatus;

    /// <param name="resolvePath">
    /// Returns the file to follow, or null when there is none yet. It is evaluated on every poll so a source
    /// that rolls over (daily event logs) can hand back a newer file.
    /// </param>
    /// <param name="description">Human-readable name of the log used in status messages, for example "R5.log".</param>
    /// <param name="backlogLines">How many trailing lines to yield when a file is first opened.</param>
    public LogFileTail(Func<string?> resolvePath, string description, int backlogLines = DefaultBacklogLines)
    {
        ArgumentNullException.ThrowIfNull(resolvePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(backlogLines);

        _resolvePath = resolvePath;
        _description = description;
        _backlogLines = backlogLines;
    }

    /// <summary>
    /// True when the last poll stopped on its per-poll read budget with more data waiting, so the caller
    /// should poll again without sleeping.
    /// </summary>
    public bool HasPending { get; private set; }

    public async ValueTask<IReadOnlyList<LogTailEvent>> PollAsync(CancellationToken cancellationToken = default)
    {
        var events = new List<LogTailEvent>();
        HasPending = false;
        try
        {
            await PollCoreAsync(events, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddConditionStatus(events, $"{_description} cannot be read right now: {ex.Message}");
        }

        return events;
    }

    private async Task PollCoreAsync(List<LogTailEvent> events, CancellationToken cancellationToken)
    {
        var path = _resolvePath();
        if (string.IsNullOrWhiteSpace(path))
        {
            MarkMissing(events);
            return;
        }

        var switching = _lastFollowedPath is not null &&
                        !string.Equals(path, _lastFollowedPath, StringComparison.OrdinalIgnoreCase);
        if (switching && _followedPath is not null)
        {
            await DrainFollowedFileAsync(events, cancellationToken);
            _followedPath = null;
        }

        FileStream stream;
        try
        {
            stream = OpenShared(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            MarkMissing(events);
            return;
        }

        await using (stream)
        {
            if (_followedPath is null)
            {
                var announce = switching || _lastConditionStatus is not null;
                if (!switching && _lastFollowedPath is not null)
                {
                    events.Add(LogTailEvent.Line(RestartMarker));
                }

                if (announce)
                {
                    events.Add(LogTailEvent.Status($"Following {Path.GetFileName(path)}."));
                }

                await EmitBacklogAsync(stream, path, events, cancellationToken);
                return;
            }

            if (await DetectRotationAsync(stream, path, cancellationToken))
            {
                events.Add(LogTailEvent.Line(RestartMarker));
                await EmitBacklogAsync(stream, path, events, cancellationToken);
                return;
            }

            _lastConditionStatus = null;
            await ReadAppendedAsync(stream, events, cancellationToken);
        }
    }

    private void MarkMissing(List<LogTailEvent> events)
    {
        if (_followedPath is not null)
        {
            _followedPath = null;
            AddConditionStatus(events, $"{_description} is missing; waiting for it to be recreated.");
            return;
        }

        AddConditionStatus(events, $"Waiting for {_description}.");
    }

    // Condition statuses (waiting, unreadable) describe a state, so they are sent once per distinct state
    // instead of on every poll.
    private void AddConditionStatus(List<LogTailEvent> events, string text)
    {
        if (string.Equals(_lastConditionStatus, text, StringComparison.Ordinal))
        {
            return;
        }

        _lastConditionStatus = text;
        events.Add(LogTailEvent.Status(text));
    }

    private static FileStream OpenShared(string path)
    {
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
            Options = FileOptions.Asynchronous
        });
    }

    // Before moving on to a newer file, collect whatever the old one received since the last poll so the
    // final lines of a rolled-over log are not lost. Best effort: the old file may already be gone.
    private async Task DrainFollowedFileAsync(List<LogTailEvent> events, CancellationToken cancellationToken)
    {
        var previousPath = _followedPath;
        if (previousPath is null)
        {
            return;
        }

        try
        {
            await using var previous = OpenShared(previousPath);
            if (!await DetectRotationAsync(previous, previousPath, cancellationToken))
            {
                await ReadAppendedAsync(previous, events, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // A log counts as restarted when it is shorter than what was already consumed, was recreated (creation
    // time changed), or no longer starts with the bytes seen when it was opened. The content check covers
    // Windows filename tunneling, which lets a recreated file inherit the old creation time.
    private async Task<bool> DetectRotationAsync(FileStream stream, string path, CancellationToken cancellationToken)
    {
        var length = stream.Length;
        if (length < _position || File.GetCreationTimeUtc(path) != _creationTimeUtc)
        {
            return true;
        }

        var head = await ReadHeadAsync(stream, length, cancellationToken);
        if (head.Length < _fingerprint.Length ||
            !head.AsSpan(0, _fingerprint.Length).SequenceEqual(_fingerprint))
        {
            return true;
        }

        if (head.Length > _fingerprint.Length)
        {
            _fingerprint = head;
        }

        return false;
    }

    private static async Task<byte[]> ReadHeadAsync(FileStream stream, long length, CancellationToken cancellationToken)
    {
        var buffer = new byte[(int)Math.Min(FingerprintLength, length)];
        var read = await ReadAtAsync(stream, 0, buffer, buffer.Length, cancellationToken);
        return read == buffer.Length ? buffer : buffer.AsSpan(0, read).ToArray();
    }

    private async Task EmitBacklogAsync(
        FileStream stream,
        string path,
        List<LogTailEvent> events,
        CancellationToken cancellationToken)
    {
        var length = stream.Length;
        _followedPath = path;
        _lastFollowedPath = path;
        _discarding = false;
        _lastConditionStatus = null;
        _creationTimeUtc = File.GetCreationTimeUtc(path);
        _fingerprint = await ReadHeadAsync(stream, length, cancellationToken);
        _position = 0;
        if (length == 0)
        {
            return;
        }

        // Grow the window backwards until it holds enough complete lines. When it does not reach the start
        // of the file, the first segment is a cut-off line and must not be shown.
        var window = (int)Math.Min(length, InitialBacklogWindow);
        byte[] buffer;
        int read;
        long start;
        while (true)
        {
            start = length - window;
            buffer = new byte[window];
            read = await ReadAtAsync(stream, start, buffer, window, cancellationToken);
            var newlines = buffer.AsSpan(0, read).Count((byte)'\n');
            var needed = _backlogLines + (start > 0 ? 1 : 0);
            if (newlines >= needed || start == 0 || window >= MaxBacklogBytes)
            {
                break;
            }

            window = (int)Math.Min(length, Math.Min(window * 2L, MaxBacklogBytes));
        }

        ProcessBacklog(buffer.AsSpan(0, read), start, events);
    }

    private void ProcessBacklog(ReadOnlySpan<byte> span, long start, List<LogTailEvent> events)
    {
        var lastNewline = span.LastIndexOf((byte)'\n');
        if (lastNewline < 0)
        {
            // No finished line yet. A partial line starting at the file head is re-read once it completes; a
            // partial line that began before the window is too long to show and is skipped.
            if (start > 0)
            {
                _position = start + span.Length;
                _discarding = true;
            }

            return;
        }

        _position = start + lastNewline + 1;
        var complete = span[..lastNewline];
        if (start > 0)
        {
            var firstNewline = complete.IndexOf((byte)'\n');
            if (firstNewline < 0)
            {
                return;
            }

            complete = complete[(firstNewline + 1)..];
        }

        var ranges = new List<Range>(Math.Min(_backlogLines, 256));
        var end = complete.Length;
        while (ranges.Count < _backlogLines)
        {
            var newline = complete[..end].LastIndexOf((byte)'\n');
            ranges.Add((newline + 1)..end);
            if (newline < 0)
            {
                break;
            }

            end = newline;
        }

        for (var index = ranges.Count - 1; index >= 0; index--)
        {
            AddLine(events, complete[ranges[index]]);
        }
    }

    private async Task ReadAppendedAsync(FileStream stream, List<LogTailEvent> events, CancellationToken cancellationToken)
    {
        var length = stream.Length;
        var startPosition = _position;
        var buffer = new byte[ChunkSize];
        while (_position < length)
        {
            if (_position - startPosition >= MaxBytesPerPoll)
            {
                HasPending = true;
                return;
            }

            var toRead = (int)Math.Min(ChunkSize, length - _position);
            var read = await ReadAtAsync(stream, _position, buffer, toRead, cancellationToken);
            if (read == 0)
            {
                return;
            }

            if (!ProcessChunk(buffer.AsSpan(0, read), length, events))
            {
                return;
            }
        }
    }

    // Consumes one chunk read at _position. Returns false when the chunk ends in an unfinished line at the end
    // of the file, which is left unconsumed until the writer completes it.
    private bool ProcessChunk(ReadOnlySpan<byte> chunk, long length, List<LogTailEvent> events)
    {
        var read = chunk.Length;
        if (_discarding)
        {
            var newline = chunk.IndexOf((byte)'\n');
            if (newline < 0)
            {
                _position += read;
                return true;
            }

            _position += newline + 1;
            _discarding = false;
            return true;
        }

        var lastNewline = chunk.LastIndexOf((byte)'\n');
        if (lastNewline < 0)
        {
            if (_position + read >= length)
            {
                return false;
            }

            // A line longer than a chunk with more data behind it: show its head, skip its remainder.
            AddLine(events, chunk);
            _position += read;
            _discarding = true;
            return true;
        }

        AddLines(events, chunk[..lastNewline]);
        _position += lastNewline + 1;
        return true;
    }

    private static async Task<int> ReadAtAsync(
        FileStream stream,
        long offset,
        byte[] buffer,
        int count,
        CancellationToken cancellationToken)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, count - total), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static void AddLines(List<LogTailEvent> events, ReadOnlySpan<byte> block)
    {
        while (true)
        {
            var newline = block.IndexOf((byte)'\n');
            AddLine(events, newline < 0 ? block : block[..newline]);
            if (newline < 0)
            {
                return;
            }

            block = block[(newline + 1)..];
        }
    }

    private static void AddLine(List<LogTailEvent> events, ReadOnlySpan<byte> lineBytes)
    {
        var text = Encoding.UTF8.GetString(lineBytes);
        text = CleanLine(text);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        events.Add(LogTailEvent.Line(text));
    }

    // Invalid UTF-8 is replaced rather than rejected. Control characters (carriage returns, ANSI escapes, a
    // byte-order mark) carry no meaning in the console and are dropped; tabs are kept.
    private static string CleanLine(string text)
    {
        var needsCleaning = false;
        foreach (var character in text)
        {
            if (IsDroppedCharacter(character))
            {
                needsCleaning = true;
                break;
            }
        }

        if (needsCleaning)
        {
            var builder = new StringBuilder(text.Length);
            foreach (var character in text)
            {
                if (!IsDroppedCharacter(character))
                {
                    builder.Append(character);
                }
            }

            text = builder.ToString();
        }

        if (text.Length <= MaxLineLength)
        {
            return text;
        }

        var cut = MaxLineLength;
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), "…");
    }

    private static bool IsDroppedCharacter(char character)
    {
        return character == '﻿' || (char.IsControl(character) && character != '\t');
    }
}
