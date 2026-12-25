namespace CodeNinja.Cli;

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
