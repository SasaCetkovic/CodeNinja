using CodeNinja.Mcp;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    private readonly Lock _mcpWarningsLock = new();
    private readonly List<string> _mcpWarnings = [];
    private Task<McpConnections>? _mcpConnect;

    private void StartMcpConnect(Func<Action<string>, CancellationToken, Task<McpConnections>>? connect, CancellationToken cancellationToken)
    {
        if (connect is null)
        {
            return;
        }

        _mcpConnect = Task.Run(() => connect(KeepMcpWarning, cancellationToken), cancellationToken);
    }

    // The line editor can't redraw after a background thread writes to the terminal.
    private void KeepMcpWarning(string line)
    {
        lock (_mcpWarningsLock)
        {
            _mcpWarnings.Add(line);
        }
    }

    private void ShowMcpWarnings()
    {
        string[] lines;
        lock (_mcpWarningsLock)
        {
            lines = [.. _mcpWarnings];
            _mcpWarnings.Clear();
        }

        foreach (var line in lines)
        {
            _terminal.WriteError(line);
        }
    }

    private async Task<(IReadOnlyList<AITool> Tools, McpConnections? Connections)> WithMcpToolsAsync(IReadOnlyList<AITool> tools)
    {
        if (_mcpConnect is not { } connect)
        {
            return (tools, null);
        }

        var connections = await connect;

        return ([.. tools, .. McpTools.Create(connections, _settings.Mcp?.Exposure)], connections);
    }

    // A canceled connector releases its own clients. A completed one may still have
    // connections that the background load never adopted.
    private async Task ReleaseMcpConnectAsync()
    {
        if (_mcpConnect is not { } connect)
        {
            return;
        }

        McpConnections connections;
        try
        {
            connections = await connect;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ReferenceEquals(connections, _mcpConnections))
        {
            await connections.DisposeAsync();
        }
    }
}
