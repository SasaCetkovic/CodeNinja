using Microsoft.Extensions.Logging;

namespace CodeNinja.Mcp;

// Keep event names distinct from diagnostics kinds so these stay in the operator log.
internal static partial class Log
{
    [LoggerMessage(EventId = 401, EventName = "mcp-server-connected", Level = LogLevel.Debug, Message = "MCP server {server} connected with {toolCount} tools")]
    public static partial void McpServerConnected(this ILogger logger, string server, int toolCount);
}
