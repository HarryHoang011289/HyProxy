using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ReverseProxy.Hosting;

/// <summary>Keeps the latest log messages of this program in memory, for the Events page.</summary>
public sealed class EventBuffer(TimeProvider time) : ILoggerProvider
{
    private const int Remembered = 300;
    private readonly Lock _lock = new();
    private readonly Queue<LoggedEvent> _events = new(Remembered);

    /// <summary>Newest first.</summary>
    public IReadOnlyList<LoggedEvent> Latest
    {
        get
        {
            lock (_lock)
            {
                return [.. _events.Reverse()];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("ReverseProxy.", StringComparison.Ordinal) ? new Logger(this) : NullLogger.Instance;

    public void Dispose()
    {
    }

    private void Add(string level, int id, string message)
    {
        lock (_lock)
        {
            if (_events.Count == Remembered)
            {
                _events.Dequeue();
            }

            _events.Enqueue(new LoggedEvent(time.GetUtcNow(), level, id, message));
        }
    }

    private sealed class Logger(EventBuffer buffer) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and < LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                var level = logLevel switch { LogLevel.Information => "info", LogLevel.Warning => "warning", _ => "error" };
                buffer.Add(level, eventId.Id, formatter(state, exception));
            }
        }
    }
}

public sealed record LoggedEvent(DateTimeOffset Time, string Level, int Id, string Message);
