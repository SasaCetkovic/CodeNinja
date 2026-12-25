using Microsoft.Extensions.Logging;

namespace CodeNinja.Session;

/// <summary>All sessions share one provider, so the log scope determines which session receives an event.</summary>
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
