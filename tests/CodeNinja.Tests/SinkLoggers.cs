using System.Text.Json.Nodes;
using CodeNinja.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests;

/// <summary>
/// Recording loggers over a test's diagnostics sink: the code under test logs its events, and the sink receives each
/// diagnostics event (its <see cref="EventId.Name"/> one of <see cref="DiagnosticEvents.Kinds"/>) through the mapping the
/// session log uses (<see cref="DiagnosticState.WriteTo{TState}"/>), so field assertions read what a session log would.
/// </summary>
internal static class SinkLoggers
{
    /// <summary>A settings loader that logs nowhere, for tests that only read settings.</summary>
    public static SettingsLoader UnloggedSettings { get; } = new(NullLogger<SettingsLoader>.Instance);

    public static ILogger<T> LoggerFor<T>(this IDiagnosticsSink sink) => new SinkLogger<T>(sink);

    /// <summary>Records every line it is given: the kind, and the fields object or the record itself.</summary>
    public sealed class RecordingSink : IDiagnosticsSink
    {
        private readonly List<(string Kind, object Fields)> _events = [];

        public IReadOnlyList<(string Kind, object Fields)> Events
        {
            get
            {
                lock (_events) return _events.ToList();
            }
        }

        public void Write(string kind, JsonObject fields)
        {
            lock (_events) _events.Add((kind, fields));
        }

        public void Write(string kind, IDiagnosticFields fields)
        {
            lock (_events) _events.Add((kind, fields));
        }
    }

    private sealed class SinkLogger<T>(IDiagnosticsSink sink) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name is { } kind && DiagnosticEvents.Kinds.Contains(kind))
            {
                DiagnosticState.WriteTo(sink, kind, state);
            }
        }
    }
}
