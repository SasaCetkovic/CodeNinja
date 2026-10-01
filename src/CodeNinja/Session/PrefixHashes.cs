using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
/// Hashes of the stable-prefix parts recorded in the session file (AD-14). Each hash is the lowercase hex
/// SHA-256 of the part's UTF-8 text; absent parts (type prompt, skill catalog, optional repo map) hash the empty text.
/// </summary>
public sealed record PrefixHashes(
    string Tools,
    string Variant,
    string TypePrompt,
    string Instructions,
    string Catalog,
    string RepoMap)
{
    public static readonly string EmptyHash = Hash(string.Empty);

    public static PrefixHashes Compute(IEnumerable<AITool> tools, string variantText, string instructionsText, string repoMapText = "", string catalogText = "", string typePromptText = "")
    {
        ArgumentNullException.ThrowIfNull(tools);
        return new PrefixHashes(
            Tools: Hash(CanonicalToolsJson(tools)),
            Variant: Hash(variantText ?? string.Empty),
            TypePrompt: Hash(typePromptText ?? string.Empty),
            Instructions: Hash(instructionsText ?? string.Empty),
            Catalog: Hash(catalogText ?? string.Empty),
            RepoMap: Hash(repoMapText ?? string.Empty));
    }

    /// <summary>
    /// Names of the parts whose hash differs from <paramref name="other"/>, in the fixed order
    /// tools, variant, typePrompt, instructions, catalog, repoMap.
    /// </summary>
    public IReadOnlyList<string> ChangedParts(PrefixHashes other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var changed = new List<string>();
        if (Tools != other.Tools) changed.Add("tools");
        if (Variant != other.Variant) changed.Add("variant");
        if (TypePrompt != other.TypePrompt) changed.Add("typePrompt");
        if (Instructions != other.Instructions) changed.Add("instructions");
        if (Catalog != other.Catalog) changed.Add("catalog");
        if (RepoMap != other.RepoMap) changed.Add("repoMap");
        return changed;
    }

    public JsonObject ToJson() => new()
    {
        ["tools"] = Tools,
        ["variant"] = Variant,
        ["typePrompt"] = TypePrompt,
        ["instructions"] = Instructions,
        ["catalog"] = Catalog,
        ["repoMap"] = RepoMap
    };

    public static PrefixHashes FromJson(JsonElement element)
    {
        string Get(string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()!
                : throw new FormatException($"prefix is missing '{name}'");

        return new PrefixHashes(Get("tools"), Get("variant"), Get("typePrompt"), Get("instructions"), Get("catalog"), Get("repoMap"));
    }

    public static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// Canonical JSON of the tools sorted by name (ordinal): <c>[{name, description, schema}, …]</c>.
    /// </summary>
    private static string CanonicalToolsJson(IEnumerable<AITool> tools)
    {
        var array = new JsonArray();
        foreach (var tool in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            JsonNode? schema = tool is AIFunctionDeclaration function
                ? JsonNode.Parse(function.JsonSchema.GetRawText())
                : null;
            array.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["schema"] = schema
            });
        }
        return array.ToJsonString();
    }
}
