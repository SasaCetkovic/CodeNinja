using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

// Scripts consume stdout as either the final answer or a JSONL stream. Diagnostics belong on stderr.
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

    // Ctrl+C reads this on another thread, so both accesses need the cancellation lock.
    private bool _answerDelivered;
    private bool _reasoningRendered;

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

    public void Write(string text)
    {
        JsonLines?.ResponseText(text);
    }

    public void WriteLine(string? line = null)
    {
        // Interactive line breaks would corrupt piped output.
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

    public void ResponseCompleted(string text, string? reasoning)
    {
        JsonLines?.Assistant(text, reasoning);
    }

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

    public void SetWakeCancellation(Func<bool> cancel)
    {
        lock (_cancellation.Gate)
        {
            _cancellation.WakeCancellation = cancel;
        }
    }

    public void HandleCancelKey(ConsoleCancelEventArgs? e = null)
    {
        _cancellation.Handle(e);
    }

    // Runs under the Ctrl+C lock.
    private void ExitOnSecondPress()
    {
        // Teardown can hang after a successful answer. Ctrl+C must still exit without changing
        // that success to a failure. Error ignores closed streams; check ClosedByResult afterward
        // in case the REPL wrote its result just before Error.
        JsonLines?.Error("Exited on Ctrl+C.", canceled: true);
        var answered = JsonLines?.ClosedByResult ?? _answerDelivered;
        _onExit(answered ? 0 : 1);
    }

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
