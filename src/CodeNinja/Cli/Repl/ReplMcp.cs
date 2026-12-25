namespace CodeNinja.Cli;

public partial class Repl
{
    internal int McpStderrRecordsSeen => _logContext.OncePerLogRecordsSeen;

    // The session's tool catalog is frozen, so /mcp changes take effect at the next start.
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
