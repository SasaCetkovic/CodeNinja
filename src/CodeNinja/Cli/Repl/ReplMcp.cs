namespace CodeNinja.Cli;

/// <summary>
///     <c>/mcp</c>: <c>codeninja mcp</c> inside the REPL, with the same syntax (<see cref="McpCommand" />) and the files of
///     <c>/config</c>. It lists the MCP servers the next start configures, and adds or removes one in a settings file. The
///     session's tool catalog stays frozen, so no server is connected, reconnected or added to the running session: every
///     change applies from the next start. Display-only: nothing reaches the model, the transcript or the session file, and
///     it needs nothing from the background startup load.
/// </summary>
public partial class Repl
{
    /// <summary>How many MCP stderr records the session's diagnostics router has seen, logged or not (a test seam).</summary>
    internal int McpStderrRecordsSeen => _mcpDiagnostics.StderrRecordsSeen;

    /// <returns>False: the session goes on.</returns>
    private async Task<bool> McpServersCommandAsync(string input, CancellationToken cancellationToken)
    {
        await McpCommand.RunInReplAsync(
            input[CommandWord(input).Length..],
            _ => Task.FromResult(ConfigEditor),
            line => _terminal.WriteLine(line),
            line => _terminal.WriteError(line),
            cancellationToken);

        return false;
    }
}
