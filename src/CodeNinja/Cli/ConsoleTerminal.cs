namespace CodeNinja.Cli;

/// <summary>
/// Standard implementation of <see cref="ITerminal"/> using System.Console and ANSI escape sequences.
/// Supports dimmed streaming reasoning, single-line collapse (`thought for &lt;n&gt;s`),
/// and dual Ctrl+C handling (turn cancel first, exit 1 second) (AC).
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

    public bool ReasoningVisible { get; set; } = true;

    public ConsoleTerminal(
        TextReader? inReader = null,
        TextWriter? outWriter = null,
        TextWriter? errorWriter = null,
        Action<int>? onExit = null)
    {
        _in = inReader ?? Console.In;
        _out = outWriter ?? Console.Out;
        _error = errorWriter ?? Console.Error;
        _onExit = onExit ?? (code => Environment.Exit(code));
        _isRealConsole = inReader == null && outWriter == null;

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

    public void Write(string text)
    {
        _out.Write(text);
        _out.Flush();
    }

    public void WriteLine(string? line = null)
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
    }

    public void WriteReasoningDelta(string delta)
    {
        if (!ReasoningVisible || string.IsNullOrEmpty(delta))
        {
            return;
        }

        _reasoningRendered = true;
        // ANSI 2m is dimmed / faint
        _out.Write($"\u001b[2m{delta}\u001b[0m");
        _out.Flush();
    }

    public void CollapseReasoning(TimeSpan duration)
    {
        if (!ReasoningVisible || !_reasoningRendered)
        {
            return;
        }

        _reasoningRendered = false;
        int seconds = Math.Max(1, (int)Math.Round(duration.TotalSeconds));
        // Clear current line if in an interactive ANSI terminal and print collapsed thought
        _out.WriteLine();
        _out.WriteLine($"\u001b[2mthought for {seconds}s\u001b[0m");
        _out.Flush();
    }

    public void WriteRetry(string reason)
    {
        _out.WriteLine($"↻ retrying: {reason}");
        _out.Flush();
    }

    public void WriteError(string error)
    {
        _error.WriteLine(error);
        _error.Flush();
    }

    public string? ReadLine()
    {
        return _in.ReadLine();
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
