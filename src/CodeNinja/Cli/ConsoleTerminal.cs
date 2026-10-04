namespace CodeNinja.Cli;

/// <summary>
/// Standard implementation of <see cref="ITerminal"/> using System.Console and ANSI escape sequences.
/// Supports dimmed streaming reasoning, single-line collapse (`thought for &lt;n&gt;s`),
/// and dual Ctrl+C handling (turn cancel first, exit 1 second) (AC).
/// Tool activity goes to stdout; the terminal tracks whether the cursor is at the start of a line, so a block of tool
/// activity never continues a line of streamed text.
/// </summary>
public class ConsoleTerminal : ITerminal, IDisposable
{
    private readonly TextReader _in;
    private readonly TextWriter _out;
    private readonly TextWriter _error;
    private readonly bool _isRealConsole;

    private readonly Action<int> _onExit;
    private readonly object _cancellationLock = new();
    private CancellationTokenSource? _activeCts;
    private bool _reasoningRendered;
    private readonly int? _width;
    // Guards the writers and _atLineStart, so tool activity from concurrent calls sees the cursor position it follows.
    private readonly object _writeLock = new();
    private bool _atLineStart = true;

    public bool ReasoningVisible { get; set; } = true;

    /// <param name="width">The tool activity width; when null, <see cref="Console.WindowWidth"/> on a real console,
    /// otherwise 80.</param>
    public ConsoleTerminal(
        TextReader? inReader = null,
        TextWriter? outWriter = null,
        TextWriter? errorWriter = null,
        Action<int>? onExit = null,
        int? width = null)
    {
        _in = inReader ?? Console.In;
        _out = outWriter ?? Console.Out;
        _error = errorWriter ?? Console.Error;
        _onExit = onExit ?? (code => Environment.Exit(code));
        _isRealConsole = inReader == null && outWriter == null;
        _width = width;

        if (_isRealConsole)
        {
            try
            {
                Console.CancelKeyPress += OnCancelKeyPress;
            }
            catch
            {
                // In environments where Console.CancelKeyPress is not supported, ignore
            }
        }
    }

    public int Width => TerminalWidth.Resolve(_width, _isRealConsole);

    public void Write(string text)
    {
        lock (_writeLock)
        {
            _out.Write(text);
            _out.Flush();
            if (!string.IsNullOrEmpty(text)) _atLineStart = text[^1] == '\n';
        }
    }

    public void WriteLine(string? line = null)
    {
        lock (_writeLock)
        {
            if (line != null)
            {
                _out.WriteLine(line);
            }
            else
            {
                _out.WriteLine();
            }
            _out.Flush();
            _atLineStart = true;
        }
    }

    public void WriteReasoningDelta(string delta)
    {
        if (!ReasoningVisible || string.IsNullOrEmpty(delta))
        {
            return;
        }

        _reasoningRendered = true;
        lock (_writeLock)
        {
            // ANSI 2m is dimmed / faint
            _out.Write($"\u001b[2m{delta}\u001b[0m");
            _out.Flush();
            _atLineStart = delta[^1] == '\n';
        }
    }

    public void CollapseReasoning(TimeSpan duration)
    {
        if (!ReasoningVisible || !_reasoningRendered)
        {
            return;
        }

        _reasoningRendered = false;
        int seconds = Math.Max(1, (int)Math.Round(duration.TotalSeconds));
        lock (_writeLock)
        {
            // Clear current line if in an interactive ANSI terminal and print collapsed thought
            _out.WriteLine();
            _out.WriteLine($"\u001b[2mthought for {seconds}s\u001b[0m");
            _out.Flush();
            _atLineStart = true;
        }
    }

    public void WriteRetry(string reason)
    {
        lock (_writeLock)
        {
            _out.WriteLine($"↻ retrying: {reason}");
            _out.Flush();
            _atLineStart = true;
        }
    }

    public void WriteError(string error)
    {
        lock (_writeLock)
        {
            _error.WriteLine(error);
            _error.Flush();
            // On a terminal both streams share the screen, so a whole stderr line leaves the cursor at a line start.
            _atLineStart = true;
        }
    }

    /// <summary>
    /// Writes the block to stdout, after a line break when the last output left the cursor mid-line.
    /// </summary>
    public void WriteToolActivity(string lines)
    {
        if (string.IsNullOrEmpty(lines))
        {
            return;
        }

        lock (_writeLock)
        {
            if (!_atLineStart)
            {
                _out.WriteLine();
            }
            _out.Write(lines);
            _out.Flush();
            _atLineStart = lines[^1] == '\n';
        }
    }

    public string? ReadLine()
    {
        string? line = _in.ReadLine();
        // The user's Enter (or the REPL's own line break at end of input) ends the prompt line.
        lock (_writeLock) _atLineStart = true;
        return line;
    }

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
        private readonly ConsoleTerminal _terminal;
        private bool _disposed;

        public TurnCancellationScope(ConsoleTerminal terminal)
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
