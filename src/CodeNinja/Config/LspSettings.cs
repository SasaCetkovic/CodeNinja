using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record LspSettings([property: JsonPropertyName("servers")] Dictionary<string, LspServerSettings>? Servers = null, [property: JsonPropertyName("timeout")] int? Timeout = null)
{
    public const int DefaultTimeout = 60;

    // Config cannot reference Lsp. Keep these IDs in sync with its server table.
    public static readonly IReadOnlyList<string> ServerIds = ["csharp", "go", "python", "rust", "typescript"];
}

public record LspServerSettings([property: JsonPropertyName("command")] string? Command = null, [property: JsonPropertyName("args")] List<string>? Args = null);
