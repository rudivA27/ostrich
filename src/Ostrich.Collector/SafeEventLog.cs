using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.EventLog;

namespace Ostrich.Collector;

/// <summary>
/// Windows Event Log output (warnings and errors) that can never stop the collector. Writing to
/// the Event Log fails when the event source is not registered and the service account may not
/// create it ("Cannot open log for source ... Access is denied", seen in CI on 2026-12-14); the
/// stock provider then throws from LogWarning and the host stops. The daily log files still
/// hold every message, so a failed Event Log write is simply dropped.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SafeEventLogProvider(string sourceName) : ILoggerProvider
{
    private readonly EventLogLoggerProvider _inner = new(new EventLogSettings { SourceName = sourceName });

    public ILogger CreateLogger(string categoryName) => new SafeLogger(_inner.CreateLogger(categoryName));

    public void Dispose() => _inner.Dispose();

    private sealed class SafeLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            try { inner.Log(logLevel, eventId, state, exception, formatter); }
            catch { /* Event Log unavailable: the log files have the message. */ }
        }
    }
}
