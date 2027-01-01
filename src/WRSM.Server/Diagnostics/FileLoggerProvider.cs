using System.Globalization;
using System.Text;

namespace WRSM.Server.Diagnostics;

// Writes WRSM's own log to wrsm_data\logs\wrsm-YYYY-MM-DD.log. WRSM is usually started without a console window, and without
// a file nothing explains afterwards why a schedule, a backup or an alert failed.
public sealed class FileLoggerProvider : ILoggerProvider
{
    public const int KeepDays = 14;
    private const long MaxFileBytes = 20 * 1024 * 1024;

    private readonly string _directory;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private string _currentPath = "";
    private bool _disposed;

    public FileLoggerProvider(string directory, TimeProvider? timeProvider = null)
    {
        _directory = directory;
        _time = timeProvider ?? TimeProvider.System;
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new FileLogger(this, categoryName);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }

    private void Write(LogLevel level, string category, string message, Exception? exception)
    {
        var now = _time.GetLocalNow();
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(level).Append("] ")
            .Append(category).Append(": ").Append(message).AppendLine();
        if (exception is not null)
        {
            line.Append(exception).AppendLine();
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var path = Path.Combine(_directory, $"wrsm-{now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.log");
                if (!string.Equals(path, _currentPath, StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(_directory);
                    DeleteOldLogs(DateOnly.FromDateTime(now.DateTime));
                    _currentPath = path;
                }

                var file = new FileInfo(path);
                if (!file.Exists || file.Length < MaxFileBytes)
                {
                    File.AppendAllText(path, line.ToString());
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must never take down what is being logged.
            }
        }
    }

    private void DeleteOldLogs(DateOnly today)
    {
        foreach (var path in Directory.EnumerateFiles(_directory, "wrsm-*.log"))
        {
            if (DateOnly.TryParseExact(
                    Path.GetFileNameWithoutExtension(path)["wrsm-".Length..],
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var day) &&
                day <= today.AddDays(-KeepDays))
            {
                File.Delete(path);
            }
        }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel >= LogLevel.Information && logLevel != LogLevel.None;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Write(logLevel, category, formatter(state, exception), exception);
            }
        }
    }
}
