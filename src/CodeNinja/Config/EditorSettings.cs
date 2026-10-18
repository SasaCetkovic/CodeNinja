using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of the external editor (<c>editor.*</c>). <c>Variable</c> (<c>editor.variable</c>) names the environment
///     variable whose editor command is tried first: <see cref="Editor" /> or <see cref="Visual" />, matched exactly,
///     <see cref="DefaultVariable" /> when unset. The other variable is the fallback when the first is unset or whitespace.
/// </summary>
public record EditorSettings([property: JsonPropertyName("variable")] string? Variable = null)
{
    public const string Editor = "EDITOR";
    public const string Visual = "VISUAL";

    /// <summary>The variable tried first when <c>editor.variable</c> is unset.</summary>
    public const string DefaultVariable = Editor;
}
