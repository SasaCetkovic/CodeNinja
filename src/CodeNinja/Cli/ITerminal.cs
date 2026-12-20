using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>A line read at the input prompt, or none because the read was preempted (<see cref="ITerminal.ReadPromptLine" />).</summary>
public readonly record struct PromptRead(string? Line, bool Preempted);

/// <summary>A steer or follow-up message submitted while a root turn is running (<see cref="ITerminal.BeginMidTurnInput" />).</summary>
public readonly record struct MidTurnInput(MidTurnInputKind Kind, string Text);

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
    ///     Whether ANSI color codes may be written to the interactive / tool-activity display stream (stdout on
    ///     <see cref="ConsoleTerminal" />, stderr on <see cref="OneShotTerminal" />): false when redirected, when
    ///     <c>TERM</c> is <c>dumb</c>, or when <c>NO_COLOR</c> is set.
    /// </summary>
    bool UseColor => false;

    /// <summary>
    ///     Whether ANSI color codes may be written to stderr: false when redirected, when <c>TERM</c> is <c>dumb</c>, or
    ///     when <c>NO_COLOR</c> is set.
    /// </summary>
    bool UseErrorColor => false;

    /// <summary>
    ///     Writes an input prompt (<c>ask&gt; </c>, <c>plan&gt; </c>, <c>edit&gt; </c>), styled when <see cref="UseColor" />
    ///     is true, while keeping the plain prompt text for line-editor column measurement.
    /// </summary>
    void WritePrompt(string prompt)
    {
        Write(prompt);
    }

    /// <summary>
    ///     Starts the liveness indicator while work is running (12 gray dashes loading one by one each second). Disposing
    ///     the returned handle stops and clears it. Non-interactive terminals return a no-op handle.
    /// </summary>
    IDisposable BeginActivity()
    {
        return NoOpDisposable.Instance;
    }

    /// <summary>
    ///     Temporarily suspends and clears the liveness indicator (for example while an external editor runs). Disposing the
    ///     returned handle resumes it if an activity scope is still open.
    /// </summary>
    IDisposable PauseActivity()
    {
        return NoOpDisposable.Instance;
    }

    /// <summary>
    ///     Reads a line from the user input stream (null on EOF/Ctrl+D). An interactive terminal may let ↑/↓ recall this
    ///     terminal's earlier submissions; a non-interactive one keeps none.
    /// </summary>
    /// <exception cref="SessionInterruptedException">
    ///     The user ended the session with Ctrl+C on an empty line (an interactive terminal only).
    /// </exception>
    string? ReadLine();

    /// <summary>
    ///     Reads a line at the REPL's input prompt, as <see cref="ReadLine" /> does, except that an interactive terminal also
    ///     asks <paramref name="preempt" /> while it waits for a key: true ends the read early, clears the prompt row and
    ///     keeps the typed draft and its cursor, which the next prompt read starts with. A terminal that cannot be
    ///     preempted reads as <see cref="ReadLine" /> does and never asks.
    /// </summary>
    /// <exception cref="SessionInterruptedException">
    ///     The user ended the session with Ctrl+C on an empty line (an interactive terminal only).
    /// </exception>
    PromptRead ReadPromptLine(Func<bool> preempt)
    {
        return new PromptRead(ReadLine(), Preempted: false);
    }

    /// <summary>
    ///     What a first Ctrl+C also does besides cancelling the registered turn: <paramref name="cancel" /> cancels the
    ///     session chat's wake runs and drops its pending wakeups, and returns whether there was any. A press with no turn to
    ///     cancel that cancels some counts as a first press, so only a second one exits. Ignored by a terminal without
    ///     Ctrl+C handling.
    /// </summary>
    void SetWakeCancellation(Func<bool> cancel)
    {
    }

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
    ///     Replaces the line editor's input history with <paramref name="entries" /> (oldest first), skipping blank entries
    ///     and consecutive duplicates. Non-interactive terminals ignore this.
    /// </summary>
    void SetHistory(IEnumerable<string> entries)
    {
    }

    /// <summary>
    ///     Clears the screen and moves the cursor to its top-left corner (<c>ESC[H</c> <c>ESC[2J</c>, leaving the scrollback
    ///     as it is) where <see cref="IsInteractive" />; elsewhere, a one-shot run's terminal included, it does nothing.
    /// </summary>
    void ClearScreen()
    {
    }

    /// <summary>
    ///     Listens for mid-turn user input while a root turn runs and calls <paramref name="onInput" /> for each submitted
    ///     steer or follow-up message. Disposing the returned scope stops the listener and flushes any output buffered while
    ///     composing. Non-interactive terminals return a no-op scope.
    /// </summary>
    IAsyncDisposable BeginMidTurnInput(Action<MidTurnInput> onInput)
    {
        return NoOpMidTurnInputScope.Instance;
    }
}

internal sealed class NoOpMidTurnInputScope : IAsyncDisposable
{
    public static readonly NoOpMidTurnInputScope Instance = new();

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}