using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Config;

[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(HookSettings))]
[JsonSerializable(typeof(McpServerSettings))]
[JsonSerializable(typeof(VerifyToolSettings))]
[JsonSerializable(typeof(VerifyRecipeSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext
{
    public static SettingsJsonContext Read { get; } = new(new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    });

    // The editor must accept the same comments as the validator.
    internal static JsonDocumentOptions DocumentOptions => new() { CommentHandling = Read.Options.ReadCommentHandling };

    public static SettingsJsonContext Write { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        IndentSize = 2,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    });
}
