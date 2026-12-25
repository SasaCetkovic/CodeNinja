using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record EditorSettings([property: JsonPropertyName("variable")] string? Variable = null)
{
    public const string Editor = "EDITOR";
    public const string Visual = "VISUAL";

    public const string DefaultVariable = Editor;
}
