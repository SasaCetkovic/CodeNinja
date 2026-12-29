using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record LspSettings([property: JsonPropertyName("servers")] Dictionary<string, LspServerSettings>? Servers = null, [property: JsonPropertyName("timeout")] int? Timeout = null)
{
    public const int DefaultTimeout = 60;

    // Only built-ins may omit languageIds. Config cannot reference Lsp, so keep these in sync with its table.
    public static readonly IReadOnlyList<string> BuiltInServerIds = ["csharp", "go", "python", "rust", "typescript"];

    internal void ValidateMappings(IEnumerable<(string Path, LspSettings? Layer)> layers)
    {
        if (Servers is null) return;

        // The merged dictionary keeps the first key's spelling and position. Visit only the winning
        // entries in source order so a conflict names the higher layer and the ID it actually used.
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, layer) in layers)
        {
            if (layer?.Servers is null) continue;

            foreach (var (id, server) in layer.Servers)
            {
                if (ReferenceEquals(server, Servers.GetValueOrDefault(id)))
                {
                    server.ValidateMappings(path, id, owners);
                }
            }
        }
    }
}

public record LspServerSettings(
    [property: JsonPropertyName("command")] string? Command = null,
    [property: JsonPropertyName("args")] List<string>? Args = null,
    [property: JsonPropertyName("languageIds")] Dictionary<string, string>? LanguageIds = null,
    [property: JsonPropertyName("rootMarkers")] List<string>? RootMarkers = null)
{
    internal void ValidateMappings(string path, string id, Dictionary<string, string> owners)
    {
        if (LanguageIds is null) return;

        foreach (var extension in LanguageIds.Keys)
        {
            if (!owners.TryAdd(extension, id))
            {
                throw new SettingsValidationException(
                    path,
                    $"lsp.servers.{DisplayText.Safe(id)}.languageIds",
                    $"Extension '{DisplayText.Safe(extension)}' is already mapped by server '{DisplayText.Safe(owners[extension])}'");
            }
        }
    }
}
