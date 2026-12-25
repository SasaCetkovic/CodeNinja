using CodeNinja.Session;

namespace CodeNinja.Cli;

public readonly record struct PromptRead(string? Line, bool Preempted);

public readonly record struct MidTurnInput(MidTurnInputKind Kind, string Text);

public interface ITerminal : ITurnTerminal
{
    bool ReasoningVisible { get; set; }

    // The editor and activity renderer need a positive width in terminal columns, not characters.
    int Width { get; }

    bool IsInteractive => false;

    bool CanReplaceErrorLine => false;

    // Tool activity uses stdout interactively and stderr in one-shot mode. Redirection can differ by stream.
    bool UseColor => false;

    bool UseErrorColor => false;

    // Keep styling out of the text the line editor measures.
    void WritePrompt(string prompt)
    {
        Write(prompt);
    }

    IDisposable BeginActivity()
    {
        return NoOpDisposable.Instance;
    }

    // The indicator must not redraw while an external editor owns the terminal.
    IDisposable PauseActivity()
    {
        return NoOpDisposable.Instance;
    }

    /// <exception cref="SessionInterruptedException">
    ///     The user ended the session with Ctrl+C on an empty line (an interactive terminal only).
    /// </exception>
    string? ReadLine();

    /// <remarks>Preemption must preserve the draft and cursor so the user can resume typing at the next prompt.</remarks>
    /// <exception cref="SessionInterruptedException">
    ///     The user ended the session with Ctrl+C on an empty line (an interactive terminal only).
    /// </exception>
    PromptRead ReadPromptLine(Func<bool> preempt)
    {
        return new PromptRead(ReadLine(), Preempted: false);
    }

    // Canceling pending wakeups counts as the first Ctrl+C even without a running turn, so only a second press exits.
    void SetWakeCancellation(Func<bool> cancel)
    {
    }

    // Tool activity must stay out of the transcript and one-shot stdout.
    void WriteToolActivity(string lines);

    // The cursor moves up only one row, so the target must still be the last line and the replacement must not wrap.
    void ReplaceErrorLine(string line)
    {
        WriteError(line);
    }

    void SetHistory(IEnumerable<string> entries)
    {
    }

    void ClearScreen()
    {
    }

    // Dispose the listener to flush output buffered while the user was composing a message.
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