using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>
///     Abstraction for terminal I/O, live streaming, dimmed reasoning, and cancellation.
///     The turn-loop members are inherited from <see cref="ITurnTerminal" />.
/// </summary>
public interface ITerminal : ITurnTerminal
{
    /// <summary>
    ///     Gets or sets whether streamed reasoning is displayed in the terminal.
    /// </summary>
    bool ReasoningVisible { get; set; }

    /// <summary>
    ///     The terminal width in columns (a wide character such as a CJK ideograph or an emoji takes two, a combining mark
    ///     none) that tool activity lines and the line editor's rows are measured against; always positive.
    /// </summary>
    int Width { get; }

    /// <summary>
    ///     Whether this is an interactive terminal: true when <see cref="ReadLine" /> reads with the line editor, that is
    ///     on a real console whose stdin and stdout are not redirected and whose <c>TERM</c> is not <c>dumb</c>.
    /// </summary>
    bool IsInteractive => false;

    /// <summary>
    ///     Whether <see cref="ReplaceErrorLine" /> rewrites the last stderr line in place: true only on a real console whose
    ///     stderr is not redirected and whose <c>TERM</c> is not <c>dumb</c>.
    /// </summary>
    bool CanReplaceErrorLine => false;

    /// <summary>
    ///     Reads a line from the user input stream (null on EOF/Ctrl+D). An interactive terminal may let ↑/↓ recall this
    ///     terminal's earlier submissions; a non-interactive one keeps none.
    /// </summary>
    /// <exception cref="SessionInterruptedException">
    ///     The user ended the session with Ctrl+C on an empty line (an interactive terminal only).
    /// </exception>
    string? ReadLine();

    /// <summary>
    ///     Writes one block of tool activity: whole lines, each ending in <c>\n</c>, written in one piece. It is
    ///     display-only and never part of the transcript. The interactive terminal writes it to stdout, starting a new line
    ///     first when streamed text left the cursor mid-line; a one-shot run writes it to stderr.
    /// </summary>
    void WriteToolActivity(string lines);

    /// <summary>
    ///     Replaces the last whole line written to stderr with <paramref name="line" /> (<c>ESC[1A</c> <c>\r</c>
    ///     <c>ESC[2K</c>, then the line and <c>\n</c>). The caller makes sure that line is the last one on the screen and
    ///     that <paramref name="line" /> does not wrap. Where <see cref="CanReplaceErrorLine" /> is false it writes the line
    ///     as <see cref="ITurnTerminal.WriteError" /> does.
    /// </summary>
    void ReplaceErrorLine(string line)
    {
        WriteError(line);
    }

    /// <summary>
    ///     Clears the screen and moves the cursor to its top-left corner (<c>ESC[H</c> <c>ESC[2J</c>, leaving the scrollback
    ///     as it is) where <see cref="IsInteractive" />; elsewhere, a one-shot run's terminal included, it does nothing.
    /// </summary>
    void ClearScreen()
    {
    }
}