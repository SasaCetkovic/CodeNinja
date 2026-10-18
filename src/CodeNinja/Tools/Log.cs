using Microsoft.Extensions.Logging;

namespace CodeNinja.Tools;

/// <summary>
///     Tools' operational events, for the operator log: <c>Debug</c>, named outside the diagnostics kinds, so the session
///     diagnostics log never writes them. No event carries a call's arguments or result.
/// </summary>
internal static partial class Log
{
    /// <summary>A tool call finished: its tool, how it ended (the <see cref="ToolCallOutcome" />, camelCase, as the jsonl events name it) and how long it took.</summary>
    [LoggerMessage(EventId = 301, EventName = "tool-call-finished", Level = LogLevel.Debug,
        Message = "tool call {tool} finished: {outcome} in {durationMs} ms")]
    public static partial void ToolCallFinished(this ILogger logger, string tool, string outcome, long durationMs);
}
