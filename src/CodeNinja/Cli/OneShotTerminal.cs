namespace CodeNinja.Cli;

/// <summary>
/// Implementation of <see cref="ITerminal"/> for non-interactive one-shot execution (AD-14).
/// Keeps stdout reserved exclusively for the model's final response text.
/// Reasoning, retries, errors and tool activity are routed to stderr.
/// Intermediate output before tool execution is suppressed from stdout.
/// </summary>
public class OneShotTerminal : ITerminal, IDisposable
{
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;
    private readonly bool _isRealConsole;

    private readonly Action<int> _onExit;
    private readonly object _cancellationLock = new();
    private CancellationTokenSource? _activeCts;
    private bool _reasoningRendered;
    private readonly int? _width;

    public bool ReasoningVisible { get; set; } = false;

    /// <param name="width">The tool activity width; when null, <see cref="Console.WindowWidth"/> on a real console,
    /// otherwise 80.</param>
    public OneShotTerminal(
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Action<int>? onExit = null,
        int? width = null)
    {
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
        _onExit = onExit ?? (code => Environment.Exit(code));
        _isRealConsole = stdout == null && stderr == null;
        _width = width;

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
        // Suppressed from stdout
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

    public void WriteRetry(string reason)
    {
        _stderr.WriteLine($"↻ retrying: {reason}");
        _stderr.Flush();
    }

    public void WriteError(string error)
    {
        _stderr.WriteLine(error);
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
                // Second Ctrl+C: Exit with code 1 (AC)
                if (e != null)
                {
                    e.Cancel = false;
                }
                _onExit(1);
            }
        }
    }

    /// <summary>
    /// Delivers the final completed answer to stdout followed by a trailing newline if absent.
    /// </summary>
    public void DeliverFinalAnswer(string? answer)
    {
        if (string.IsNullOrEmpty(answer))
        {
            return;
        }

        _stdout.Write(answer);
        if (!answer.EndsWith('\n'))
        {
            _stdout.WriteLine();
        }
        _stdout.Flush();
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
