using Microsoft.Extensions.Logging;

namespace CodeNinja.Config;

// Keep these events out of DiagnosticEvents.Kinds so they stay in the operator log.
// Never log setting values.
internal static partial class Log
{
    [LoggerMessage(EventId = 101, EventName = "settings-file-loaded", Level = LogLevel.Debug, Message = "settings file loaded: {path}")]
    public static partial void SettingsFileLoaded(this ILogger logger, string path);
}
