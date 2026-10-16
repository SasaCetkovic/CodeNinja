namespace CodeNinja.Cli;

/// <summary>
///     The console terminals: a <see cref="ConsoleTerminal" /> for an interactive session, which can run only while stdout
///     is not redirected, and a <see cref="OneShotTerminal" /> on the console for a one-shot run.
/// </summary>
internal sealed class TerminalFactory(IStandardStreams streams) : ITerminalFactory
{
    public bool CanRunInteractive => !streams.IsOutputRedirected;

    public ITerminal CreateInteractive()
    {
        return new ConsoleTerminal();
    }

    public OneShotTerminal CreateOneShot(JsonLinesOutput? jsonLines)
    {
        return new OneShotTerminal(jsonLines: jsonLines);
    }
}
