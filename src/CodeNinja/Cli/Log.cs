using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

// Keep event names distinct from diagnostics kinds so these stay out of the session log.
// Never log prompt, response or tool content.
internal static partial class Log
{
    [LoggerMessage(EventId = 501, EventName = "session-log-bound", Level = LogLevel.Debug, Message = "session log bound: {sessionId} at {file}")]
    public static partial void SessionLogBound(this ILogger logger, string sessionId, string file);

    [LoggerMessage(EventId = 502, EventName = "child-finished", Level = LogLevel.Debug, Message = "child {childId} finished: {outcome}")]
    public static partial void ChildFinished(this ILogger logger, string childId, string outcome);
}
