using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     Cli's operational events, for the operator log: <c>Debug</c>, named outside the diagnostics kinds, so the session
///     diagnostics log never writes them. No event carries prompt, response or tool content.
/// </summary>
internal static partial class Log
{
    /// <summary>The REPL's session log was bound to a session (at startup, on a resume or after a handoff).</summary>
    [LoggerMessage(EventId = 501, EventName = "session-log-bound", Level = LogLevel.Debug, Message = "session log bound: {sessionId} at {file}")]
    public static partial void SessionLogBound(this ILogger logger, string sessionId, string file);

    /// <summary>A child finished: <c>completed</c>, <c>failed</c> or <c>canceled</c>.</summary>
    [LoggerMessage(EventId = 502, EventName = "child-finished", Level = LogLevel.Debug, Message = "child {childId} finished: {outcome}")]
    public static partial void ChildFinished(this ILogger logger, string childId, string outcome);
}
