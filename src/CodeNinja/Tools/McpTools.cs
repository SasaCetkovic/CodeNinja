using CodeNinja.Mcp;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

public static class McpTools
{
    public const string DiscoverName = "McpDiscover";
    public const string CallName = "McpCall";

    public static IEnumerable<ToolFunction> Create(McpConnections connections, string? exposure = null)
    {
        return exposure == McpSettings.Discovery
            ? new McpCatalog(connections.Tools).Wrappers()
            : connections.Tools.Select(Direct);
    }

    internal static ToolFunction Direct(McpToolDescriptor tool)
    {
        return new ToolFunction(
            tool.Name,
            tool.Description,
            tool.InputSchema.GetRawText(),
            tool.Access,
            (arguments, ct) => tool.Invoke(arguments.ToDictionary(p => p.Key, p => p.Value), ct));
    }

    // Agent type permissions always name operations, not the wrappers shared by a catalog.
    internal static IEnumerable<string> OperationNames(IEnumerable<AITool> tools)
    {
        foreach (var tool in tools)
        {
            if (tool is not ToolFunction { Catalog: { } catalog })
            {
                yield return tool.Name;
            }
            else if (tool.Name == CallName)
            {
                foreach (var name in catalog.Names)
                {
                    yield return name;
                }
            }
        }
    }

    // Start from the parent's exposed tools, never from all connections. Even a forged
    // McpCall must not resolve an operation omitted from this child's catalog.
    internal static IReadOnlyList<AITool> ForChild(IReadOnlyList<AITool> tools, IReadOnlyList<string>? allowed)
    {
        if (allowed is null)
        {
            return tools;
        }

        if (tools.OfType<ToolFunction>().FirstOrDefault(t => t.Name == CallName)?.Catalog is { } catalog)
        {
            return [.. tools.Where(t => t is not ToolFunction { Catalog: not null }), .. catalog.Restrict(allowed).Wrappers()];
        }

        // The gate still enforces the list. Don't send a child the schemas of excluded
        // direct operations, or let a guessed alias reveal them via validation errors.
        return tools.Where(t => !t.Name.StartsWith("mcp__", StringComparison.Ordinal) || allowed.Contains(t.Name, StringComparer.Ordinal)).ToArray();
    }
}
