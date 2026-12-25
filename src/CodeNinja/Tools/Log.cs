using Microsoft.Extensions.Logging;

namespace CodeNinja.Tools;

// Keep event names distinct from diagnostics kinds so these stay out of the session diagnostics log.
// Never log tool arguments or results.
internal static partial class Log
{
    [LoggerMessage(EventId = 301, EventName = "tool-call-finished", Level = LogLevel.Debug,
        Message = "tool call {tool} finished: {outcome} in {durationMs} ms")]
    public static partial void ToolCallFinished(this ILogger logger, string tool, string outcome, long durationMs);
}
