using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Config;

/// <summary>
///     Writes the <see cref="DiagnosticEvents" /> logged through its loggers to one <see cref="IDiagnosticsSink" />: the
///     entry's <see cref="EventId.Name" /> is the line's <c>kind</c>, and the state's pairs, in their order, are its fields.
///     An entry without an event name (a plain <c>LogInformation</c>, say) writes nothing. One <see cref="IDiagnosticFields" />
///     value reaches the sink as that record, and one <see cref="JsonObject" /> value as those fields; any other pairs
///     become fields, the generator's <c>{OriginalFormat}</c> and the envelope's <c>ts</c>, <c>session</c> and <c>kind</c>
///     left out. A value is written as JSON null, a boolean, a string or a number, a <see cref="JsonNode" /> as a copy,
///     a <see cref="DateTime" /> or <see cref="DateTimeOffset" /> in the round-trip (ISO-8601) format, and anything else
///     as its invariant-culture text. Diagnostics never break a turn, so every failure is swallowed.
/// </summary>
/// <remarks>The provider does not own the sink: disposing it leaves the sink open.</remarks>
public sealed class DiagnosticsLoggerProvider : ILoggerProvider
{
    private const string _OriginalFormat = "{OriginalFormat}";
    private readonly DiagnosticsLogger _logger;

    public DiagnosticsLoggerProvider(IDiagnosticsSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        _logger = new DiagnosticsLogger(sink);
    }

    /// <summary>The logger of every category: the category is not part of a diagnostics line.</summary>
    public ILogger CreateLogger(string categoryName)
    {
        return _logger;
    }

    public void Dispose()
    {
    }

    /// <summary>A state value as a diagnostics field value.</summary>
    internal static JsonNode? FieldValue(object? value)
    {
        return value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            bool flag => JsonValue.Create(flag),
            string text => JsonValue.Create(text),
            int number => JsonValue.Create(number),
            long number => JsonValue.Create(number),
            short number => JsonValue.Create(number),
            byte number => JsonValue.Create(number),
            sbyte number => JsonValue.Create(number),
            ushort number => JsonValue.Create(number),
            uint number => JsonValue.Create(number),
            ulong number => JsonValue.Create(number),
            double number when double.IsFinite(number) => JsonValue.Create(number),
            float number when float.IsFinite(number) => JsonValue.Create(number),
            decimal number => JsonValue.Create(number),
            DateTime time => JsonValue.Create(time.ToString("O", CultureInfo.InvariantCulture)),
            DateTimeOffset time => JsonValue.Create(time.ToString("O", CultureInfo.InvariantCulture)),
            IFormattable formattable => JsonValue.Create(formattable.ToString(null, CultureInfo.InvariantCulture)),
            _ => JsonValue.Create(value.ToString())
        };
    }

    private static void Write<TState>(IDiagnosticsSink sink, string kind, TState state)
    {
        var pairs = Pairs(state);
        if (pairs.Count == 1)
        {
            switch (pairs[0].Value)
            {
                case IDiagnosticFields record:
                    sink.Write(kind, record);

                    return;
                case JsonObject spread:
                    sink.Write(kind, spread);

                    return;
            }
        }

        var fields = new JsonObject();
        foreach (var (name, value) in pairs)
        {
            if (name is not ("ts" or "session" or "kind"))
            {
                fields[name] = FieldValue(value);
            }
        }

        sink.Write(kind, fields);
    }

    /// <summary>The state's pairs without <c>{OriginalFormat}</c>; none for a state that is no list of pairs.</summary>
    private static List<KeyValuePair<string, object?>> Pairs<TState>(TState state)
    {
        var pairs = new List<KeyValuePair<string, object?>>();
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
        {
            foreach (var pair in values)
            {
                if (pair.Key != _OriginalFormat)
                {
                    pairs.Add(pair);
                }
            }
        }

        return pairs;
    }

    private sealed class DiagnosticsLogger(IDiagnosticsSink sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel != LogLevel.None;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.None || string.IsNullOrEmpty(eventId.Name))
            {
                return;
            }

            try
            {
                Write(sink, eventId.Name, state);
            }
            catch
            {
                // Diagnostics never break a turn.
            }
        }
    }
}

/// <summary>The logger factories diagnostics events are written through.</summary>
public static class DiagnosticsLogging
{
    /// <summary>
    ///     A factory whose loggers write to <paramref name="sink" /> (<see cref="DiagnosticsLoggerProvider" />) and, when
    ///     <paramref name="forwardTo" /> is set, also to <paramref name="forwardTo" />'s logger of the same category, so a
    ///     provider registered there sees every event too; a failure there, creating a logger included, is swallowed as
    ///     well. The factory does not own the sink, and disposing it leaves both open.
    /// </summary>
    public static ILoggerFactory CreateFactory(IDiagnosticsSink sink, ILoggerFactory? forwardTo)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ILoggerProvider[] providers = forwardTo is null
            ? [new DiagnosticsLoggerProvider(sink)]
            : [new DiagnosticsLoggerProvider(sink), new ForwardingLoggerProvider(forwardTo)];

        return new LoggerFactory(providers);
    }

    private sealed class ForwardingLoggerProvider(ILoggerFactory target) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName)
        {
            try
            {
                return new SwallowingLogger(target.CreateLogger(categoryName));
            }
            catch
            {
                // Diagnostics never break a turn: the events still reach the sink.
                return NullLogger.Instance;
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class SwallowingLogger(ILogger inner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            try
            {
                return inner.BeginScope(state);
            }
            catch
            {
                return null;
            }
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            try
            {
                return inner.IsEnabled(logLevel);
            }
            catch
            {
                return false;
            }
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
            }
            catch
            {
                // Diagnostics never break a turn.
            }
        }
    }
}
