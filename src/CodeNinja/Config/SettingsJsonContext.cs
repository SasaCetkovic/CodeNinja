using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Source-generated serialization metadata for the settings records, exposed as compile-time typed contexts for
///     default, case-insensitive reading and indented writing — no reflection and no runtime <c>GetTypeInfo&lt;T&gt;</c>.
/// </summary>
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(HookSettings))]
[JsonSerializable(typeof(McpServerSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext
{
    /// <summary>Case-insensitive deserialization for settings files and <c>.mcp.json</c> / <c>.claude</c> hooks.</summary>
    public static SettingsJsonContext Read { get; } = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    });

    /// <summary>Use the same comment policy for validation and for the editor's mutable tree.</summary>
    internal static JsonDocumentOptions DocumentOptions => new() { CommentHandling = Read.Options.ReadCommentHandling };

    /// <summary>CamelCase JSON, 2-space indent, unset keys left out (for seeded settings and <c>defaults</c> output).</summary>
    public static SettingsJsonContext Write { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        IndentSize = 2,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    });
}
