using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
/// Implementation of <see cref="ITerminal"/> for non-interactive one-shot execution (AD-14).
/// Keeps stdout reserved exclusively for the model's final response text.
/// Reasoning, retries, errors and tool activity are routed to stderr.
/// Intermediate output before tool execution is suppressed from stdout.
/// With <c>--output-format jsonl</c>, stdout carries the run's <see cref="JsonLinesOutput"/> event stream instead, and
/// the final answer becomes its <c>result</c> event.
/// </summary>
public class OneShotTerminal : ITerminal, IDisposable
{
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly bool _isRealConsole;

    private readonly Action<int> _onExit;
    private readonly object _cancellationLock = new();
    private CancellationTokenSource? _activeCts;
    // Text mode: the final answer is on stdout (DeliverFinalAnswer ran). Guarded by _cancellationLock, as Ctrl+C reads
    // it on another thread. In jsonl mode the answered state is the stream's own (ClosedByResult).
    private bool _answerDelivered;
    private bool _reasoningRendered;
    private readonly int? _width;
    private readonly bool _rewritableError;
    private readonly JsonLinesOutput? _jsonLines;

    public bool ReasoningVisible { get; set; } = false;

    /// <summary>The run's stdout event stream with <c>--output-format jsonl</c>; null in text mode.</summary>
    public JsonLinesOutput? JsonLines => _jsonLines;

    /// <param name="width">The tool activity width; when null, <see cref="Console.WindowWidth"/> on a real console,
    /// otherwise 80.</param>
    /// <param name="jsonLines">The event stream that replaces the plain final answer on stdout; null in text mode.</param>
    /// <param name="rewritableError">Test seam: whether <see cref="CanReplaceErrorLine"/> is true; when null, it is true
    /// only on a real console where <see cref="ErrorLineRewritable.Value"/>. Unset in production.</param>
    public OneShotTerminal(
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Action<int>? onExit = null,
        int? width = null,
        JsonLinesOutput? jsonLines = null,
        bool? rewritableError = null)
    {
        _jsonLines = jsonLines;
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
        _onExit = onExit ?? (code => Environment.Exit(code));
        _isRealConsole = stdout == null && stderr == null;
        _width = width;
        _rewritableError = rewritableError ?? (_isRealConsole && ErrorLineRewritable.Value);

        if (_isRealConsole)
        {
            try
            {
                Console.CancelKeyPress += OnCancelKeyPress;
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Intermediate text chunks are suppressed from stdout to keep stdout reserved
    /// exclusively for the final completed answer.
    /// </summary>
    public void Write(string text)
    {
        // Suppressed from stdout; in jsonl mode it is held for the response's assistant event.
        _jsonLines?.ResponseText(text);
    }

    /// <summary>
    /// Newlines during turn execution are suppressed from stdout.
    /// </summary>
    public void WriteLine(string? line = null)
    {
        // Suppressed from stdout
    }

    public void WriteReasoningDelta(string delta)
    {
        _jsonLines?.ResponseReasoning(delta);
        if (!ReasoningVisible || string.IsNullOrEmpty(delta))
        {
            return;
        }

        _reasoningRendered = true;
        _stderr.Write($"\u001b[2m{delta}\u001b[0m");
        _stderr.Flush();
    }

    public void CollapseReasoning(TimeSpan duration)
    {
        if (!ReasoningVisible || !_reasoningRendered)
        {
            return;
        }

        _reasoningRendered = false;
        int seconds = Math.Max(1, (int)Math.Round(duration.TotalSeconds));
        _stderr.WriteLine();
        _stderr.WriteLine($"\u001b[2mthought for {seconds}s\u001b[0m");
        _stderr.Flush();
    }

    /// <summary>
    /// Writes the committed response's <c>assistant</c> event in jsonl mode; nothing in text mode.
    /// </summary>
    public void ResponseCompleted(string text, string? reasoning)
    {
        _jsonLines?.Assistant(text, reasoning);
    }

    /// <summary>
    /// Writes the call's <c>toolCall</c> and <c>notExecuted</c> <c>toolResult</c> events in jsonl mode; nothing in text
    /// mode.
    /// </summary>
    public void CallNotExecuted(FunctionCallContent call)
    {
        _jsonLines?.CallNotExecuted(call);
    }

    public void WriteRetry(string reason)
    {
        _jsonLines?.ResponseDiscarded();
        _stderr.WriteLine($"↻ retrying: {reason}");
        _stderr.Flush();
    }

    public void WriteError(string error)
    {
        _stderr.WriteLine(error);
        _stderr.Flush();
    }

    /// <summary>True on a real console whose stderr is not redirected and whose <c>TERM</c> is not <c>dumb</c>.</summary>
    public bool CanReplaceErrorLine => _rewritableError;

    /// <summary>
    /// Rewrites the last stderr line in place where <see cref="CanReplaceErrorLine"/>; otherwise writes the line as
    /// <see cref="WriteError"/> does.
    /// </summary>
    public void ReplaceErrorLine(string line)
    {
        if (!CanReplaceErrorLine)
        {
            WriteError(line);
            return;
        }

        _stderr.Write(ErrorLineRewritable.Replace + line + "\n");
        _stderr.Flush();
    }

    public int Width => TerminalWidth.Resolve(_width, _isRealConsole);

    /// <summary>
    /// Writes the block to stderr, so stdout keeps only the final answer.
    /// </summary>
    public void WriteToolActivity(string lines)
    {
        if (string.IsNullOrEmpty(lines))
        {
            return;
        }

        _stderr.Write(lines);
        _stderr.Flush();
    }

    public string? ReadLine() => null;

    public IDisposable RegisterTurnCancellation(CancellationTokenSource cts)
    {
        lock (_cancellationLock)
        {
            _activeCts = cts;
        }

        return new TurnCancellationScope(this);
    }

    private void UnregisterTurnCancellation()
    {
        lock (_cancellationLock)
        {
            _activeCts = null;
        }
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        HandleCancelKey(e);
    }

    public void HandleCancelKey(ConsoleCancelEventArgs? e = null)
    {
        lock (_cancellationLock)
        {
            if (_activeCts != null && !_activeCts.IsCancellationRequested)
            {
                // First Ctrl+C: Cancel current turn through the cancellation token (AC)
                if (e != null)
                {
                    e.Cancel = true;
                }
                try
                {
                    _activeCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            else
            {
                // Second Ctrl+C, or one with no turn to cancel: Exit with code 1 (AC); the event stream still ends with
                // its error line. Once the run's successful outcome is on stdout (the text answer, or the jsonl
                // result event), the run has succeeded and only its teardown remains (MCP shutdown, Repl dispose):
                // exit with the run's own code 0 and write nothing (DW-200). The key still ends the process, as
                // teardown can hang.
                if (e != null)
                {
                    e.Cancel = false;
                }
                // Error is dropped on a stream already closed, by result or by error, so nothing follows the last
                // line. Reading ClosedByResult after it also covers a result the Repl wrote just before it.
                _jsonLines?.Error("Exited on Ctrl+C.", cancelled: true);
                bool answered = _jsonLines?.ClosedByResult ?? _answerDelivered;
                _onExit(answered ? 0 : 1);
            }
        }
    }

    /// <summary>
    /// Delivers the final completed answer to stdout followed by a trailing newline if absent; in jsonl mode it is the
    /// <c>result</c> event, written also when the answer is empty. Afterwards a Ctrl+C with no turn to cancel exits
    /// with code 0, the run's own.
    /// </summary>
    public void DeliverFinalAnswer(string? answer)
    {
        if (_jsonLines != null)
        {
            _jsonLines.Result(answer ?? string.Empty);
            return;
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

        lock (_cancellationLock)
        {
            _answerDelivered = true;
        }
    }

    public void Dispose()
    {
        if (_isRealConsole)
        {
            try
            {
                Console.CancelKeyPress -= OnCancelKeyPress;
            }
            catch
            {
            }
        }
    }

    private sealed class TurnCancellationScope : IDisposable
    {
        private readonly OneShotTerminal _terminal;
        private bool _disposed;

        public TurnCancellationScope(OneShotTerminal terminal)
        {
            _terminal = terminal;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                _terminal.UnregisterTurnCancellation();
            }
        }
    }
}
