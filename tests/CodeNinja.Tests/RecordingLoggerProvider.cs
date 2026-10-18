using Microsoft.Extensions.Logging;

namespace CodeNinja.Tests;

/// <summary>Records every entry its loggers receive, with the category, level, state's pairs and formatted message.</summary>
internal sealed class RecordingLoggerProvider : ILoggerProvider
{
    private readonly List<Entry> _entries = [];

    public IReadOnlyList<Entry> Entries
    {
        get
        {
            lock (_entries) return _entries.ToList();
        }
    }

    public ILogger CreateLogger(string categoryName) => new RecordingLogger(this, categoryName);
    public void Dispose() { }

    internal sealed record Entry(string Category, LogLevel Level, EventId EventId, IReadOnlyList<KeyValuePair<string, object?>> Pairs, string Message);

    private sealed class RecordingLogger(RecordingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var pairs = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
            lock (owner._entries) owner._entries.Add(new Entry(category, logLevel, eventId, pairs.ToList(), formatter(state, exception)));
        }
    }
}
