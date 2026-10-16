namespace CodeNinja.Cli;

/// <summary>Makes the terminal a session runs on. The caller owns each terminal and disposes it.</summary>
internal interface ITerminalFactory
{
    /// <summary>Whether an interactive session can run: <see cref="CreateInteractive" /> gives a terminal to run it on.</summary>
    bool CanRunInteractive { get; }

    /// <summary>The terminal of an interactive or resumed session; disposed by the caller when it is <see cref="IDisposable" />.</summary>
    ITerminal CreateInteractive();

    /// <summary>The terminal of a one-shot run, which forwards response text to <paramref name="jsonLines" /> when set.</summary>
    OneShotTerminal CreateOneShot(JsonLinesOutput? jsonLines);
}
