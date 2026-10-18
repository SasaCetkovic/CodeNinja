using Microsoft.Extensions.Logging;

namespace CodeNinja.Mcp;

/// <summary>
///     Mcp's operational events, for the operator log: <c>Debug</c>, named outside the diagnostics kinds, so the session
///     diagnostics log never writes them.
/// </summary>
internal static partial class Log
{
    /// <summary>An MCP server connected, and how many of its tools the session gets.</summary>
    [LoggerMessage(EventId = 401, EventName = "mcp-server-connected", Level = LogLevel.Debug, Message = "MCP server {server} connected with {toolCount} tools")]
    public static partial void McpServerConnected(this ILogger logger, string server, int toolCount);
}
