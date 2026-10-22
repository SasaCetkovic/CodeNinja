using CodeNinja.Mcp;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     The MCP servers of the interactive new-session start (<see cref="ReplOptions.BackgroundLoad" />): they connect on
///     the thread pool while the prompt is already drawn, and the background load waits for them, adds their tools to the
///     tools it adopts and adopts the connections. The connector's warnings are kept, never printed from the background
///     (the line editor cannot redraw after a foreign write): they reach stderr before the next prompt, or when a turn
///     waits for the load. Disposal cancels a connect still in progress, whose clients it releases itself, and releases
///     connections the load never adopted. One-shot runs, the command-line <c>--resume</c> and a REPL given its
///     connections connect before the REPL exists, as before.
/// </summary>
public partial class Repl
{
    private readonly Lock _mcpWarningsLock = new();

    // The connector's warnings, kept until they can be printed.
    private readonly List<string> _mcpWarnings = [];

    // The background connect; null unless this REPL connects its servers itself.
    private Task<McpConnections>? _mcpConnect;

    /// <summary>
    ///     Starts <paramref name="connect" />, when there is one, on the thread pool under <paramref name="cancellationToken" />
    ///     (the session lifetime), in the caller's log scope, which the servers' stderr readers keep.
    /// </summary>
    private void StartMcpConnect(Func<Action<string>, CancellationToken, Task<McpConnections>>? connect, CancellationToken cancellationToken)
    {
        if (connect is null)
        {
            return;
        }

        _mcpConnect = Task.Run(() => connect(KeepMcpWarning, cancellationToken), cancellationToken);
    }

    /// <summary>A connector warning, kept for <see cref="ShowMcpWarnings" />; it may come from any thread.</summary>
    private void KeepMcpWarning(string line)
    {
        lock (_mcpWarningsLock)
        {
            _mcpWarnings.Add(line);
        }
    }

    /// <summary>Prints the connector's warnings kept so far, once each, on the REPL's flow.</summary>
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

    /// <summary>
    ///     The tools the background load adopts: <paramref name="tools" /> with the connected servers' tools added, once
    ///     the connect has ended, and the connections; <paramref name="tools" /> and no connections when this REPL connects
    ///     nothing itself.
    /// </summary>
    private async Task<(IReadOnlyList<AITool> Tools, McpConnections? Connections)> WithMcpToolsAsync(IReadOnlyList<AITool> tools)
    {
        if (_mcpConnect is not { } connect)
        {
            return (tools, null);
        }

        var connections = await connect;

        return ([.. tools, .. McpTools.Create(connections)], connections);
    }

    /// <summary>
    ///     At disposal, once the session lifetime is canceled and the load has ended: waits for the connect, which a
    ///     cancellation ends with its clients released, and disposes connections the load did not adopt.
    /// </summary>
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
