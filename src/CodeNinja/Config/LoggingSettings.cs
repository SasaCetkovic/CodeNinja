using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     The operator log (<c>logging.*</c>). <c>File</c> (<c>logging.file</c>) turns it on: a JSON-lines file, its path
///     allowing a leading <c>~</c> and <c>${VAR}</c> references. Only user settings may set it; a project layer's value is
///     ignored with a warning. <c>LogLevel</c> (<c>logging.logLevel</c>) maps <see cref="DefaultCategory" /> and category
///     prefixes to one of <see cref="Levels" />, both matched ignoring case; the longest matching prefix wins, and the
///     default is <see cref="DefaultLevel" />. The levels filter the file only, never the session diagnostics log. Layers
///     merge <c>logLevel</c> entry by entry, a higher layer's entry for the same name winning.
/// </summary>
public record LoggingSettings(
    [property: JsonPropertyName("logLevel")]
    Dictionary<string, string>? LogLevel = null,
    [property: JsonPropertyName("file")]
    string? File = null)
{
    /// <summary>The <c>logging.logLevel</c> key whose level applies to every category no prefix matches.</summary>
    public const string DefaultCategory = "default";

    /// <summary>The level of a category no entry matches.</summary>
    public const Microsoft.Extensions.Logging.LogLevel DefaultLevel = Microsoft.Extensions.Logging.LogLevel.Information;

    /// <summary>The values <c>logging.logLevel</c> accepts, matched ignoring case, from the most to the least verbose.</summary>
    public static readonly IReadOnlyList<string> Levels = ["Trace", "Debug", "Information", "Warning", "Error", "Critical", "None"];

    /// <summary>The level <paramref name="text" /> names, ignoring case; false for anything else.</summary>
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
