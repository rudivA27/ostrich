using System.Collections.Concurrent;
using System.Text;

namespace Ostrich.Collector;

/// <summary>
/// Writes the collector's log to daily text files, %ProgramData%\Ostrich\logs\collector-yyyyMMdd.log,
/// and deletes files older than <see cref="KeepDays"/> days. The Windows Event Log only receives
/// warnings and errors; these files also hold the information messages (status every 5 minutes,
/// connections, configuration changes).
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    public const int KeepDays = 14;
    private readonly string _directory;
    private readonly string _prefix;
    private readonly Lock _lock = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private StreamWriter? _writer;
    private DateOnly _day;

    public FileLoggerProvider(string directory, string prefix)
    {
        _directory = directory;
        _prefix = prefix;
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    internal void Write(string category, LogLevel level, string message, Exception? ex)
    {
        var now = DateTime.Now;
        var sb = new StringBuilder(160);
        sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ').Append(Level(level)).Append(' ')
          .Append(ShortCategory(category)).Append(": ").Append(message);
        if (ex is not null) sb.AppendLine().Append(ex);
        lock (_lock)
        {
            try
            {
                var day = DateOnly.FromDateTime(now);
                if (_writer is null || day != _day)
                {
                    _writer?.Dispose();
                    Directory.CreateDirectory(_directory);
                    var stream = new FileStream(Path.Combine(_directory, $"{_prefix}-{now:yyyyMMdd}.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                    _day = day;
                    DeleteOld();
                }
                _writer.WriteLine(sb.ToString());
            }
            catch (Exception)
            {
                // Logging must never stop the collector (disk full, folder removed...).
                _writer?.Dispose();
                _writer = null;
            }
        }
    }

    private void DeleteOld()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-KeepDays);
            foreach (var f in Directory.EnumerateFiles(_directory, $"{_prefix}-*.log"))
                if (File.GetLastWriteTime(f) < cutoff) File.Delete(f);
        }
        catch (Exception) { /* best effort */ }
    }

    private static string Level(LogLevel l) => l switch
    {
        LogLevel.Trace => "TRC", LogLevel.Debug => "DBG", LogLevel.Information => "INF",
        LogLevel.Warning => "WRN", LogLevel.Error => "ERR", _ => "CRT",
    };

    private static string ShortCategory(string c)
    {
        var i = c.LastIndexOf('.');
        return i >= 0 && c.StartsWith("Ostrich.", StringComparison.Ordinal) ? c[(i + 1)..] : c;
    }

    public void Dispose()
    {
        lock (_lock) { _writer?.Dispose(); _writer = null; }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            provider.Write(category, logLevel, formatter(state, exception), exception);
        }
    }
}
