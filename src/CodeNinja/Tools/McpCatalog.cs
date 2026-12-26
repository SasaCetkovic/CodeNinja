using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Mcp;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

// A frozen view of eligible operations. No connection settings, transport metadata or
// dynamic server-side searches: projecting an agent's subset preserves the original aliases.
internal sealed class McpCatalog
{
    public const string Missing = "error: unknown MCP alias. Use McpDiscover with a query, then copy the exact alias.";

    private readonly Entry[] _entries;
    private readonly Dictionary<string, ToolFunction> _functions;

    public McpCatalog(IReadOnlyList<McpToolDescriptor> descriptors)
        : this(descriptors.Select(d => new Entry(d.Server, d.RawName, McpTools.Direct(d))).ToArray())
    {
    }

    private McpCatalog(Entry[] entries)
    {
        // McpConnections supplies ordinal alias order after filtering and collision resolution.
        _entries = entries;
        _functions = entries.ToDictionary(e => e.Function.Name, e => e.Function, StringComparer.Ordinal);
    }

    public IEnumerable<string> Names => _functions.Keys;

    public McpCatalog Restrict(IReadOnlyList<string> allowed)
    {
        var names = allowed.ToHashSet(StringComparer.Ordinal);

        return new McpCatalog(_entries.Where(e => names.Contains(e.Function.Name)).ToArray());
    }

    // Called by both the batch sequencer (before validation) and the dispatcher.
    public ToolFunction? Resolve(IDictionary<string, object?>? envelope)
    {
        if (envelope?.TryGetValue("alias", out var value) != true)
        {
            return null;
        }

        return value switch
        {
            string alias => _functions.GetValueOrDefault(alias),
            JsonElement { ValueKind: JsonValueKind.String } element => _functions.GetValueOrDefault(element.GetString()!),
            _ => null
        };
    }

    public IEnumerable<ToolFunction> Wrappers()
    {
        if (_entries.Length == 0)
        {
            yield break;
        }

        yield return new ToolFunction(
            McpTools.DiscoverName,
            "Search MCP operations by query (omit to list all). Page with nextOffset as offset. Pass only an exact alias to get its input schema before McpCall.",
            """
            {"type":"object","properties":{
              "query":{"type":"string"},"offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":20},"alias":{"type":"string","minLength":1}
            },"additionalProperties":false}
            """,
            ToolAccess.Read,
            (args, ct) => Task.FromResult(Discover(args, ct))) { Catalog = this };

        // Only ToolInvoker may dispatch this envelope. Invoking the function directly
        // must never reach an operation outside the normal validation, gate and hook path.
        yield return new ToolFunction(
            McpTools.CallName,
            "Call an MCP operation using the exact alias and arguments object from its McpDiscover schema.",
            """
            {"type":"object","properties":{
              "alias":{"type":"string","minLength":1},"arguments":{"type":"object"}
            },"required":["alias","arguments"],"additionalProperties":false}
            """,
            ToolAccess.Exec,
            (_, _) => Task.FromResult("error: McpCall requires the tool invoker")) { Catalog = this };
    }

    private string Discover(AIFunctionArguments args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (args.ContainsKey("alias"))
        {
            if (args.Count != 1)
            {
                return "error: use alias alone for exact lookup, or query, offset and limit for search";
            }

            return Resolve(args) is { } function ? Describe(function, exact: true).ToJsonString() : Missing;
        }

        var query = ToolArgs.GetString(args, "query")?.Trim() ?? "";
        var offset = ToolArgs.GetInt(args, "offset") ?? 0;
        var limit = ToolArgs.GetInt(args, "limit") ?? 10;
        var matches = new JsonArray();
        var page = new JsonObject { ["matches"] = matches };
        var seen = 0;
        foreach (var entry in _entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!entry.Matches(query) || seen++ < offset)
            {
                continue;
            }

            if (matches.Count == limit)
            {
                page["nextOffset"] = offset + limit;
                break;
            }

            matches.Add(Describe(entry.Function, exact: false));
        }

        return page.ToJsonString();
    }

    private static JsonNode Describe(ToolFunction function, bool exact)
    {
        var text = function.Description;
        if (!exact && text.Length > 160)
        {
            text = text[..(char.IsHighSurrogate(text[159]) ? 159 : 160)] + "…";
        }

        var result = new JsonObject
        {
            ["alias"] = function.Name,
            ["access"] = ToolFunction.GetAccess(function).ToString().ToLowerInvariant(),
            ["description"] = exact ? text : DisplayText.OneLine(text)
        };
        if (exact)
        {
            result["inputSchema"] = JsonNode.Parse(function.JsonSchema.GetRawText());
        }

        return result;
    }

    private sealed record Entry(string Server, string RawName, ToolFunction Function)
    {
        public bool Matches(string query) =>
            Function.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Function.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            RawName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Server.Contains(query, StringComparison.OrdinalIgnoreCase);
    }
}
