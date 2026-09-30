using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>
/// Abstraction for terminal I/O, live streaming, dimmed reasoning, and cancellation (FR1, AC).
/// The turn-loop members are inherited from <see cref="ITurnTerminal"/>.
/// </summary>
public interface ITerminal : ITurnTerminal
{
    /// <summary>
    /// Gets or sets whether streamed reasoning is displayed in the terminal.
    /// </summary>
    bool ReasoningVisible { get; set; }

    /// <summary>
    /// Reads a line from the user input stream (null on EOF/Ctrl+D).
    /// </summary>
    string? ReadLine();
}
