using Microsoft.Extensions.Logging;

namespace CodeNinja.Config;

/// <summary>
///     Config's operational events, for the operator log: <c>Debug</c>, named outside <see cref="DiagnosticEvents.Kinds" />,
///     so the session diagnostics log never writes them. No event carries a setting's value.
/// </summary>
internal static partial class Log
{
    /// <summary>A settings file (CodeNinja, Claude or <c>.mcp.json</c>) was read.</summary>
    [LoggerMessage(EventId = 101, EventName = "settings-file-loaded", Level = LogLevel.Debug, Message = "settings file loaded: {path}")]
    public static partial void SettingsFileLoaded(this ILogger logger, string path);
}
