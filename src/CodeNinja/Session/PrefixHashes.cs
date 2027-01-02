using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

public sealed record PrefixHashes(
    string Tools,
    string Variant,
    string ProjectRoot,
    string TypePrompt,
    string Instructions,
    string Catalog,
    string RepoMap)
{
    private static readonly string _emptyHash = Hash(string.Empty);

    public static PrefixHashes Compute(IEnumerable<AITool> tools, PrefixParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(tools);

        parts = parts.Effective();
        return new PrefixHashes(
            Hash(CanonicalToolsJson(tools)),
            Hash(parts.Variant),
            Hash(parts.ProjectRoot),
            Hash(parts.TypePrompt),
            Hash(parts.Instructions),
            Hash(parts.Catalog),
            Hash(parts.RepoMap));
    }

    public IReadOnlyList<string> ChangedParts(PrefixHashes other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var changed = new List<string>();
        if (Tools != other.Tools)
        {
            changed.Add("tools");
        }

        if (Variant != other.Variant)
        {
            changed.Add("variant");
        }

        if (ProjectRoot != other.ProjectRoot)
        {
            changed.Add("projectRoot");
        }

        if (TypePrompt != other.TypePrompt)
        {
            changed.Add("typePrompt");
        }

        if (Instructions != other.Instructions)
        {
            changed.Add("instructions");
        }

        if (Catalog != other.Catalog)
        {
            changed.Add("catalog");
        }

        if (RepoMap != other.RepoMap)
        {
            changed.Add("repoMap");
        }

        return changed;
    }

    public JsonObject ToJson()
    {
        return JsonSerializer.SerializeToNode(this, SessionJsonContext.Default.PrefixHashes)?.AsObject() ?? new JsonObject();
    }

    /// <summary>Older sessions lack <c>projectRoot</c>. Use the empty hash so resume reports the new part as changed.</summary>
    public static PrefixHashes FromJson(JsonElement element)
    {
        string Get(string name)
        {
            return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()!
                : throw new FormatException($"prefix is missing '{name}'");
        }

        string GetOptional(string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return _emptyHash;
            }

            return value.ValueKind == JsonValueKind.String
                ? value.GetString()!
                : throw new FormatException($"prefix '{name}' is not a string");
        }

        return new PrefixHashes(Get("tools"), Get("variant"), GetOptional("projectRoot"), Get("typePrompt"), Get("instructions"), Get("catalog"), Get("repoMap"));
    }

    private static string Hash(string text)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static string CanonicalToolsJson(IEnumerable<AITool> tools)
    {
        var entries = new List<CanonicalToolEntry>();
        foreach (var tool in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            JsonElement? schema = tool is AIFunctionDeclaration function ? function.JsonSchema : null;
            entries.Add(new CanonicalToolEntry(tool.Name, tool.Description, schema));
        }

        return JsonSerializer.Serialize(entries, SessionJsonContext.Default.ListCanonicalToolEntry);
    }
}
