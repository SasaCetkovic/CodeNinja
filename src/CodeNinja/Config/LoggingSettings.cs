using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// Only the user may choose where operator logs are written. Project settings must not redirect them.
public record LoggingSettings(
    [property: JsonPropertyName("logLevel")]
    Dictionary<string, string>? LogLevel = null,
    [property: JsonPropertyName("file")]
    string? File = null)
{
    public const string DefaultCategory = "default";

    public const Microsoft.Extensions.Logging.LogLevel DefaultLevel = Microsoft.Extensions.Logging.LogLevel.Information;

    // Keep enum order: TryParseLevel casts the index to LogLevel.
    public static readonly IReadOnlyList<string> Levels = ["Trace", "Debug", "Information", "Warning", "Error", "Critical", "None"];

    public static bool TryParseLevel(string? text, out Microsoft.Extensions.Logging.LogLevel level)
    {
        for (var i = 0; i < Levels.Count; i++)
        {
            if (string.Equals(text, Levels[i], StringComparison.OrdinalIgnoreCase))
            {
                level = (Microsoft.Extensions.Logging.LogLevel)i;

                return true;
            }
        }

        level = DefaultLevel;

        return false;
    }
}
