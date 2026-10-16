namespace CodeNinja.Cli;

/// <summary>
///     The Ctrl+C handling both terminals share (B5): the turn being run, registered for its duration, and what a Ctrl+C
///     does. The first one cancels the registered turn through its token (the key's default action, ending the process,
///     is canceled); any other, with no turn running or its turn already canceled, keeps that default action and runs
///     the terminal's own second-press action, under the same lock.
/// </summary>
internal sealed class TurnCancellation
{
    private readonly Action _onSecondPress;
    private CancellationTokenSource? _active;
    private bool _subscribed;

    /// <param name="onSecondPress">What a Ctrl+C with no turn left to cancel does, for example exiting with code 1.</param>
    public TurnCancellation(Action onSecondPress)
    {
        _onSecondPress = onSecondPress;
    }

    /// <summary>The lock every Ctrl+C runs under; a terminal may guard its own state with it, too.</summary>
    public Lock Gate { get; } = new();

    /// <summary>Makes <paramref name="cts" /> the turn a Ctrl+C cancels until the returned scope is disposed.</summary>
    public IDisposable Register(CancellationTokenSource cts)
    {
        lock (Gate)
        {
            _active = cts;
        }

        return new Scope(this);
    }

    /// <summary>Handles one Ctrl+C; <paramref name="e" /> is null when it comes from a key read, not from the console.</summary>
    public void Handle(ConsoleCancelEventArgs? e)
    {
        lock (Gate)
        {
            if (_active != null && !_active.IsCancellationRequested)
            {
                // First Ctrl+C: Cancel current turn through the cancellation token (AC)
                if (e != null)
                {
                    e.Cancel = true;
                }

                try
                {
                    _active.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
            else
            {
                // Second Ctrl+C: the key's default action stays, and the terminal decides the rest (AC)
                if (e != null)
                {
                    e.Cancel = false;
                }

                _onSecondPress();
            }
        }
    }

    /// <summary>Routes the console's Ctrl+C to <see cref="Handle" />; where the console cannot report it, nothing happens.</summary>
    public void SubscribeToConsole()
    {
        try
        {
            Console.CancelKeyPress += OnCancelKeyPress;
            _subscribed = true;
        }
        catch
        {
            // In environments where Console.CancelKeyPress is not supported, ignore
        }
    }

    /// <summary>Stops routing the console's Ctrl+C; a no-op when <see cref="SubscribeToConsole" /> did not subscribe.</summary>
    public void UnsubscribeFromConsole()
    {
        if (!_subscribed)
        {
            return;
        }

        try
        {
            Console.CancelKeyPress -= OnCancelKeyPress;
        }
        catch
        {
        }

        _subscribed = false;
    }

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
    {
        Handle(e);
    }

    private void Unregister()
    {
        lock (Gate)
        {
            _active = null;
        }
    }

    private sealed class Scope(TurnCancellation owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            owner.Unregister();
        }
    }
}

/// <summary>The text both terminals write the same way (B5).</summary>
internal static class TerminalText
{
    /// <summary>Streamed reasoning, dimmed (ANSI 2m).</summary>
    public static string Dimmed(string text)
    {
        return $"\u001b[2m{text}\u001b[0m";
    }

    /// <summary>The dimmed line that replaces shown reasoning once it ends: <c>thought for &lt;n&gt;s</c>, at least 1 s.</summary>
    public static string Thought(TimeSpan duration)
    {
        var seconds = Math.Max(1, (int)Math.Round(duration.TotalSeconds));

        return Dimmed($"thought for {seconds}s");
    }

    /// <summary>The line a discarded attempt leaves.</summary>
    public static string Retry(string reason)
    {
        return $"↻ retrying: {reason}";
    }

    /// <summary>What rewrites the last stderr line with <paramref name="line" />.</summary>
    public static string ReplacedErrorLine(string line)
    {
        return ErrorLineRewritable.Replace + line + "\n";
    }
}
