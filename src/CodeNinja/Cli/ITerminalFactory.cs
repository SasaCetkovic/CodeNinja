namespace CodeNinja.Cli;

// Callers own the terminals and must dispose those that implement IDisposable.
internal interface ITerminalFactory
{
    bool CanRunInteractive { get; }

    ITerminal CreateInteractive();

    OneShotTerminal CreateOneShot(JsonLinesOutput? jsonLines);
}
