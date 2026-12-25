namespace CodeNinja.Cli;

internal sealed class TurnCancellation
{
    private readonly Action _onSecondPress;
    private CancellationTokenSource? _active;
    private bool _subscribed;

    public TurnCancellation(Action onSecondPress)
    {
        _onSecondPress = onSecondPress;
    }

    // Terminals can use the same lock to keep state changes from racing Ctrl+C.
    public Lock Gate { get; } = new();

    // Return true for pending wakeups too, so canceling them doesn't exit the process.
    public Func<bool>? WakeCancellation { get; set; }

    public IDisposable Register(CancellationTokenSource cts)
    {
        lock (Gate)
        {
            _active = cts;
        }

        return new Scope(this);
    }

    // A direct key read has no ConsoleCancelEventArgs.
    public void Handle(ConsoleCancelEventArgs? e)
    {
        lock (Gate)
        {
            if (_active != null && !_active.IsCancellationRequested)
            {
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
                if (e != null)
                {
                    e.Cancel = true;
                }
            }
            else
            {
                if (e != null)
                {
                    e.Cancel = false;
                }

                _onSecondPress();
            }
        }
    }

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

    public void SubscribeToConsole()
    {
        try
        {
            Console.CancelKeyPress += OnCancelKeyPress;
            _subscribed = true;
        }
        catch
        {
            // Some hosts don't support Console.CancelKeyPress.
        }
    }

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
