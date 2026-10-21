namespace CodeNinja.Cli;

/// <summary>
///     The Ctrl+C handling both terminals share: the turn being run, registered for its duration, and what a Ctrl+C
///     does. The first one cancels the registered turn through its token and the session chat's wake runs through
///     <see cref="WakeCancellation" /> (the key's default action, ending the process, is canceled); one with no turn running
///     or its turn already canceled is a first press too when it cancels some wake run or pending wakeup. Any other keeps
///     that default action and runs the terminal's own second-press action, under the same lock.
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

    /// <summary>
    ///     Cancels the session chat's wake runs and drops its pending wakeups, returning whether there was any; null when
    ///     there is no chat. Called on every press, under <see cref="Gate" />.
    /// </summary>
    public Func<bool>? WakeCancellation { get; set; }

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
                // First Ctrl+C: Cancel current turn through the cancellation token, and every wake run with it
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

                CancelWakeRuns();
            }
            else if (CancelWakeRuns())
            {
                // First Ctrl+C while only wake runs run: they are canceled, and the next press exits
                if (e != null)
                {
                    e.Cancel = true;
                }
            }
            else
            {
                // Second Ctrl+C: the key's default action stays, and the terminal decides the rest
                if (e != null)
                {
                    e.Cancel = false;
                }

                _onSecondPress();
            }
        }
    }

    /// <summary>Cancels the wake runs through <see cref="WakeCancellation" />; whether it canceled any. A failure cancels none.</summary>
    private bool CancelWakeRuns()
    {
        try
        {
            return WakeCancellation?.Invoke() == true;
        }
        catch
        {
            return false;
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
