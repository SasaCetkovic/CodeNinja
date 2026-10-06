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
    /// The terminal width in columns (a wide character such as a CJK ideograph or an emoji takes two, a combining mark
    /// none) that tool activity lines and the line editor's rows are measured against; always positive.
    /// </summary>
    int Width { get; }

    /// <summary>
    /// Reads a line from the user input stream (null on EOF/Ctrl+D). An interactive terminal may let ↑/↓ recall this
    /// terminal's earlier submissions; a non-interactive one keeps none.
    /// </summary>
    string? ReadLine();

    /// <summary>
    /// Writes one block of tool activity (FR21): whole lines, each ending in <c>\n</c>, written in one piece. It is
    /// display-only and never part of the transcript. The interactive terminal writes it to stdout, starting a new line
    /// first when streamed text left the cursor mid-line; a one-shot run writes it to stderr.
    /// </summary>
    void WriteToolActivity(string lines);
}
