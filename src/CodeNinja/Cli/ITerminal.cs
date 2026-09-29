namespace CodeNinja.Cli;

/// <summary>
/// Abstraction for terminal I/O, live streaming, dimmed reasoning, and cancellation (FR1, AC).
/// </summary>
public interface ITerminal
{
    /// <summary>
    /// Gets or sets whether streamed reasoning is displayed in the terminal.
    /// </summary>
    bool ReasoningVisible { get; set; }

    /// <summary>
    /// Writes text directly to standard output.
    /// </summary>
    void Write(string text);

    /// <summary>
    /// Writes a line of text to standard output.
    /// </summary>
    void WriteLine(string? line = null);

    /// <summary>
    /// Writes a reasoning delta dimmed while it streams.
    /// </summary>
    void WriteReasoningDelta(string delta);

    /// <summary>
    /// Collapses the streamed reasoning to one line: `thought for &lt;n&gt;s`.
    /// </summary>
    void CollapseReasoning(TimeSpan duration);

    /// <summary>
    /// Writes the line <c>↻ retrying: &lt;reason&gt;</c> to standard output after a rejected attempt.
    /// </summary>
    void WriteRetry(string reason);

    /// <summary>
    /// Writes an error message to standard error.
    /// </summary>
    void WriteError(string error);

    /// <summary>
    /// Reads a line from the user input stream (null on EOF/Ctrl+D).
    /// </summary>
    string? ReadLine();

    /// <summary>
    /// Registers a cancellation token source for an active turn, intercepting Ctrl+C.
    /// Disposing the returned handle unregisters the turn.
    /// </summary>
    IDisposable RegisterTurnCancellation(CancellationTokenSource cts);
}
