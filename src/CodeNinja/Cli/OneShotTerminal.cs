using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     Implementation of <see cref="ITerminal" /> for non-interactive one-shot execution.
///     Keeps stdout reserved exclusively for the model's final response text.
///     Reasoning, retries, errors and tool activity are routed to stderr.
///     Intermediate output before tool execution is suppressed from stdout.
///     With <c>--output-format jsonl</c>, stdout carries the run's <see cref="JsonLinesOutput" /> event stream instead, and
///     the final answer becomes its <c>result</c> event.
/// </summary>
public class OneShotTerminal : ITerminal, IDisposable
{
    private readonly TurnCancellation _cancellation;
    private readonly bool _isRealConsole;
    private readonly ActivityIndicator? _activity;

    private readonly Action<int> _onExit;
    private readonly TextWriter _stderr;
    private readonly TextWriter _stdout;
    private readonly int? _width;
    private readonly Lock _writeLock = new();

    // Text mode: the final answer is on stdout (DeliverFinalAnswer ran). Guarded by the Ctrl+C lock, as Ctrl+C reads
    // it on another thread. In jsonl mode the answered state is the stream's own (ClosedByResult).
    private bool _answerDelivered;
    private bool _reasoningRendered;

    /// <param name="width">
    ///     The tool activity width; when null, <see cref="Console.WindowWidth" /> on a real console,
    ///     otherwise 80.
    /// </param>
    /// <param name="jsonLines">The event stream that replaces the plain final answer on stdout; null in text mode.</param>
    /// <param name="rewritableError">
    ///     Test seam: whether <see cref="CanReplaceErrorLine" /> is true; when null, it is true
    ///     only on a real console where <see cref="ErrorLineRewritable.Value" />. Unset in production.
    /// </param>
    /// <param name="useColor">
    ///     Test seam: whether ANSI colors are enabled on stderr; when null, enabled only on a real console when stderr is
    ///     not redirected, <c>TERM</c> is not <c>dumb</c>, and <c>NO_COLOR</c> is unset. Unset in production.
    /// </param>
    /// <param name="showActivityIndicator">
    ///     Test seam: whether <see cref="BeginActivity" /> draws the liveness dashes on stderr; when null, enabled only on a
    ///     real console with rewritable stderr and without <c>--output-format jsonl</c>. Unset in production.
    /// </param>
    /// <param name="timeProvider">Test seam: clock driving the liveness indicator; <see cref="TimeProvider.System" /> when null.</param>
    /// <param name="activityInterval">Test seam: tick interval for the liveness indicator; 1 second when null.</param>
    public OneShotTerminal(
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Action<int>? onExit = null,
        int? width = null,
        JsonLinesOutput? jsonLines = null,
        bool? rewritableError = null,
        bool? useColor = null,
        bool? showActivityIndicator = null,
        TimeProvider? timeProvider = null,
        TimeSpan? activityInterval = null)
    {
        JsonLines = jsonLines;
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
        _onExit = onExit ?? (code => Environment.Exit(code));
        _cancellation = new TurnCancellation(ExitOnSecondPress);
        _isRealConsole = stdout == null && stderr == null;
        _width = width;
        CanReplaceErrorLine = rewritableError ?? (_isRealConsole && ErrorLineRewritable.Value);
        UseColor = useColor ?? (_isRealConsole && TerminalStyle.StderrColorEnabled());

        if (jsonLines == null && (showActivityIndicator ?? (_isRealConsole && CanReplaceErrorLine)))
        {
            _activity = new ActivityIndicator(
                _stderr,
                _writeLock,
                () => !_reasoningRendered,
                () => Width,
                UseColor,
                timeProvider,
                activityInterval);
        }

        if (_isRealConsole)
        {
            _cancellation.SubscribeToConsole();
        }
    }

    /// <summary>The run's stdout event stream with <c>--output-format jsonl</c>; null in text mode.</summary>
    public JsonLinesOutput? JsonLines { get; }

    public void Dispose()
    {
        _activity?.Dispose();
        if (_isRealConsole)
        {
            _cancellation.UnsubscribeFromConsole();
        }
    }

    public bool ReasoningVisible { get; set; } = false;

    /// <summary>
    ///     Intermediate text chunks are suppressed from stdout to keep stdout reserved
    ///     exclusively for the final completed answer.
    /// </summary>
    public void Write(string text)
    {
        // Suppressed from stdout; in jsonl mode it is held for the response's assistant event.
        JsonLines?.ResponseText(text);
    }

    /// <summary>
    ///     Newlines during turn execution are suppressed from stdout.
    /// </summary>
    public void WriteLine(string? line = null)
    {
        // Suppressed from stdout
    }

    public void WriteReasoningDelta(string delta)
    {
        JsonLines?.ResponseReasoning(delta);

        if (!ReasoningVisible || string.IsNullOrEmpty(delta))
        {
            return;
        }

        lock (_writeLock)
        {
            _activity?.BeforeOutputLocked();
            _reasoningRendered = true;
            _stderr.Write(TerminalText.Dimmed(delta));
            _stderr.Flush();
        }
    }

    public void CollapseReasoning(TimeSpan duration)
    {
        if (!ReasoningVisible)
        {
            return;
        }

        lock (_writeLock)
        {
            if (!_reasoningRendered)
            {
                return;
            }

            _activity?.BeforeOutputLocked();
            _reasoningRendered = false;
            _stderr.WriteLine();
            _stderr.WriteLine(TerminalText.Thought(duration));
            _stderr.Flush();
        }
    }

    /// <summary>
    ///     Writes the committed response's <c>assistant</c> event in jsonl mode; nothing in text mode.
    /// </summary>
    public void ResponseCompleted(string text, string? reasoning)
    {
        JsonLines?.Assistant(text, reasoning);
    }

    /// <summary>
    ///     Writes the call's <c>toolCall</c> and <c>notExecuted</c> <c>toolResult</c> events in jsonl mode; nothing in text
    ///     mode.
    /// </summary>
    public void CallNotExecuted(FunctionCallContent call)
    {
        JsonLines?.CallNotExecuted(call);
    }

    public void WriteRetry(string reason)
    {
        JsonLines?.ResponseDiscarded();
        lock (_writeLock)
        {
            _activity?.BeforeOutputLocked();
            var text = TerminalText.Retry(reason);
            _stderr.WriteLine(UseErrorColor ? TerminalStyle.YellowText(text) : text);
            _stderr.Flush();
        }
    }

    public void WriteError(string error)
    {
        lock (_writeLock)
        {
            _activity?.BeforeOutputLocked();
            _stderr.WriteLine(UseErrorColor ? TerminalStyle.StyleErrorLine(error) : error);
            _stderr.Flush();
        }
    }

    /// <summary>True on a real console whose stderr is not redirected and whose <c>TERM</c> is not <c>dumb</c>.</summary>
    public bool CanReplaceErrorLine { get; }

    /// <inheritdoc />
    public bool UseColor { get; }

    /// <inheritdoc />
    public bool UseErrorColor => UseColor;

    /// <inheritdoc />
    public IDisposable BeginActivity()
    {
        return _activity?.Begin() ?? NoOpDisposable.Instance;
    }

    /// <inheritdoc />
    public IDisposable PauseActivity()
    {
        return _activity?.Pause() ?? NoOpDisposable.Instance;
    }

    /// <summary>
    ///     Rewrites the last stderr line in place where <see cref="CanReplaceErrorLine" />; otherwise writes the line as
    ///     <see cref="WriteError" /> does.
    /// </summary>
    public void ReplaceErrorLine(string line)
    {
        if (!CanReplaceErrorLine)
        {
            WriteError(line);

            return;
        }

        lock (_writeLock)
        {
            _activity?.BeforeOutputLocked();
            var formatted = UseErrorColor ? TerminalStyle.StyleErrorLine(line) : line;
            _stderr.Write(TerminalText.ReplacedErrorLine(formatted));
            _stderr.Flush();
        }
    }

    public int Width => TerminalWidth.Resolve(_width, _isRealConsole);

    /// <summary>
    ///     Writes the block to stderr, so stdout keeps only the final answer.
    /// </summary>
    public void WriteToolActivity(string lines)
    {
        if (string.IsNullOrEmpty(lines))
        {
            return;
        }

        lock (_writeLock)
        {
            _activity?.BeforeOutputLocked();
            _stderr.Write(lines);
            _stderr.Flush();
        }
    }

    public string? ReadLine()
    {
        return null;
    }

    public IDisposable RegisterTurnCancellation(CancellationTokenSource cts)
    {
        return _cancellation.Register(cts);
    }

    /// <summary>The first Ctrl+C also cancels the session chat's wake runs (<see cref="TurnCancellation.WakeCancellation" />).</summary>
    public void SetWakeCancellation(Func<bool> cancel)
    {
        lock (_cancellation.Gate)
        {
            _cancellation.WakeCancellation = cancel;
        }
    }

    /// <summary>
    ///     Handles one Ctrl+C: the first cancels the running turn; a second, or one with no turn running, exits.
    /// </summary>
    public void HandleCancelKey(ConsoleCancelEventArgs? e = null)
    {
        _cancellation.Handle(e);
    }

    // Runs under the Ctrl+C lock.
    private void ExitOnSecondPress()
    {
        // Second Ctrl+C, or one with no turn to cancel: Exit with code 1; the event stream still ends with
        // its error line. Once the run's successful outcome is on stdout (the text answer, or the jsonl
        // result event), the run has succeeded and only its teardown remains (MCP shutdown, Repl dispose):
        // exit with the run's own code 0 and write nothing. The key still ends the process, as
        // teardown can hang.
        // Error is dropped on a stream already closed, by result or by error, so nothing follows the last
        // line. Reading ClosedByResult after it also covers a result the Repl wrote just before it.
        JsonLines?.Error("Exited on Ctrl+C.", canceled: true);
        var answered = JsonLines?.ClosedByResult ?? _answerDelivered;
        _onExit(answered ? 0 : 1);
    }

    /// <summary>
    ///     Delivers the final completed answer to stdout followed by a trailing newline if absent; in jsonl mode it is the
    ///     <c>result</c> event, written also when the answer is empty. Afterwards a Ctrl+C with no turn to cancel exits
    ///     with code 0, the run's own.
    /// </summary>
    public void DeliverFinalAnswer(string? answer)
    {
        if (JsonLines != null)
        {
            JsonLines.Result(answer ?? string.Empty);

            return;
        }

        lock (_writeLock)
        {
            _activity?.BeforeOutputLocked();
        }

        if (!string.IsNullOrEmpty(answer))
        {
            _stdout.Write(answer);
            if (!answer.EndsWith('\n'))
            {
                _stdout.WriteLine();
            }

            _stdout.Flush();
        }

        lock (_cancellation.Gate)
        {
            _answerDelivered = true;
        }
    }
}
