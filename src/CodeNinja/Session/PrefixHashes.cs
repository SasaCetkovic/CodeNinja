using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
///     Hashes of the stable-prefix parts recorded in the session file (AD-14). Each hash is the lowercase hex
///     SHA-256 of the part's UTF-8 text; absent parts (type prompt, skill catalog, optional repo map) hash the empty text.
///     <see cref="ProjectRoot" /> hashes the project-root line (DW-112); a session file written before that part existed
///     has no <c>projectRoot</c> key, which reads as <see cref="_emptyHash" />.
/// </summary>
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

    /// <summary>
    ///     Hashes every part of <paramref name="parts" />, so no part is dropped.
    /// </summary>
    public static PrefixHashes Compute(IEnumerable<AITool> tools, PrefixParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        return Compute(tools, parts.Variant, parts.Instructions, parts.RepoMap, parts.Catalog, parts.TypePrompt, parts.ProjectRoot);
    }

    private static PrefixHashes Compute(IEnumerable<AITool> tools, string variantText, string instructionsText, string repoMapText = "", string catalogText = "", string typePromptText = "", string projectRootText = "")
    {
        ArgumentNullException.ThrowIfNull(tools);

        return new PrefixHashes(
            Hash(CanonicalToolsJson(tools)),
            Hash(variantText),
            Hash(projectRootText),
            Hash(typePromptText),
            Hash(instructionsText),
            Hash(catalogText),
            Hash(repoMapText));
    }

    /// <summary>
    ///     Names of the parts whose hash differs from <paramref name="other" />, in the fixed order
    ///     tools, variant, projectRoot, typePrompt, instructions, catalog, repoMap.
    /// </summary>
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
        return new JsonObject
        {
            ["tools"] = Tools,
            ["variant"] = Variant,
            ["projectRoot"] = ProjectRoot,
            ["typePrompt"] = TypePrompt,
            ["instructions"] = Instructions,
            ["catalog"] = Catalog,
            ["repoMap"] = RepoMap
        };
    }

    /// <summary>
    ///     Reads a recorded <c>prefix</c> object. Every part is required except <c>projectRoot</c>, which session files
    ///     written before DW-112 lack: a missing one reads as <see cref="_emptyHash" />, so it reports as changed on resume.
    ///     A present part that is not a string throws <see cref="FormatException" />.
    /// </summary>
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
            return !element.TryGetProperty(name, out var value) ? _emptyHash
                : value.ValueKind == JsonValueKind.String ? value.GetString()!
                : throw new FormatException($"prefix '{name}' is not a string");
        }

        return new PrefixHashes(Get("tools"), Get("variant"), GetOptional("projectRoot"), Get("typePrompt"), Get("instructions"), Get("catalog"), Get("repoMap"));
    }

    private static string Hash(string text)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    ///     Canonical JSON of the tools sorted by name (ordinal): <c>[{name, description, schema}, …]</c>.
    /// </summary>
    private static string CanonicalToolsJson(IEnumerable<AITool> tools)
    {
        var array = new JsonArray();
        foreach (var tool in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var schema = tool is AIFunctionDeclaration function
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
