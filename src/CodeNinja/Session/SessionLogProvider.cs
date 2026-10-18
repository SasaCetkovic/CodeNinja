using CodeNinja.Config;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Session;

/// <summary>
///     The session diagnostics log: writes each <see cref="DiagnosticEvents" /> entry, one whose <see cref="EventId.Name" />
///     is one of <see cref="DiagnosticEvents.Kinds" />, to the innermost <see cref="SessionLogContext" /> of the log scopes
///     it was logged in, at every level, as one <c>&lt;sessionId&gt;.log.jsonl</c> line
///     (<see cref="DiagnosticState.WriteTo{TState}" />): the name is the line's <c>kind</c> and the state's pairs are its
///     fields. An entry with another name or none, or logged outside every session scope, writes nothing. Its loggers
///     ignore the category, and diagnostics never break a turn, so every failure is swallowed.
/// </summary>
/// <remarks>One provider serves every session in the process: the scope, not the logger, says where a line goes.</remarks>
public sealed class SessionLogProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly SessionLogger _logger;
    private IExternalScopeProvider? _scopes;

    public SessionLogProvider()
    {
        _logger = new SessionLogger(this);
    }

    public ILogger CreateLogger(string categoryName)
    {
        return _logger;
    }

    public void Dispose()
    {
    }

    public void SetScopeProvider(IExternalScopeProvider scopeProvider)
    {
        _scopes = scopeProvider;
    }

    private sealed class SessionLogger(SessionLogProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return provider._scopes?.Push(state);
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel != LogLevel.None;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                if (logLevel == LogLevel.None || eventId.Name is not { } kind || !DiagnosticEvents.Kinds.Contains(kind) ||
                    SessionLogContext.Innermost(provider._scopes) is not { } context)
                {
                    return;
                }

                DiagnosticState.WriteTo(context, kind, state);
            }
            catch
            {
                // Diagnostics never break a turn.
            }
        }
    }
}
