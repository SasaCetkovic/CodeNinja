using CodeNinja.Config;
using CodeNinja.Mcp;

namespace CodeNinja.Tools;

public static class McpTools
{
    public static IEnumerable<ToolFunction> Create(McpConnections connections)
    {
        return connections.Tools.Select(tool => new ToolFunction(
            tool.Name,
            tool.Description,
            tool.InputSchema.GetRawText(),
            tool.Access,
            (arguments, ct) => tool.Invoke(arguments.ToDictionary(p => p.Key, p => p.Value), ct)));
    }
}