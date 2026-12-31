namespace CodeNinja.Cli;

internal sealed record VerifyRequest(string Agent, bool Test, IReadOnlyList<string> Filters, bool FollowEdits = false)
{
    internal Action<VerifyObservation>? Observed { get; init; }
}

internal static class VerifyQueueClock
{
    // Use the system's monotonic clock in production. Injected clocks may implement only UTC and timers.
    internal static TimeSpan Now(TimeProvider clock) => ReferenceEquals(clock, TimeProvider.System)
        ? clock.GetElapsedTime(0) : TimeSpan.FromTicks(clock.GetUtcNow().Ticks);
}

/// <summary>One independent result and test cancellation token within a shared build group.</summary>
internal sealed class VerifyWork : IDisposable
{
    private const int _queued = 0;
    private const int _running = 1;
    private const int _stopping = 2;
    private const int _settled = 3;

    private readonly CancellationToken _caller;
    private readonly CancellationToken _room;
    private readonly TimeProvider _clock;
    private readonly TaskCompletionSource<string> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Run cancellation callbacks in the executor off the queue/timeout path. Do not dispose this
    // CTS: an abandoned delegate or a callback already dispatched can still observe its token.
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenRegistration _callerRegistration;
    private readonly CancellationTokenRegistration _roomRegistration;
    private readonly ITimer _queueTimer;
    private TimeSpan _runDeadline;
    private int _phase;
    private volatile bool _unsafeOutputs;

    internal VerifyWork(
        VerifyRequest request,
        CancellationToken caller,
        CancellationToken room,
        TimeProvider clock,
        TimeSpan queueLimit)
    {
        Request = request;
        QueuedAt = VerifyQueueClock.Now(clock);
        CancellationToken = _stop.Token;
        _caller = caller;
        _room = room;
        _clock = clock;
        QueueDeadline = QueuedAt + queueLimit;
        _callerRegistration = caller.UnsafeRegister(static (state, _) => ((VerifyWork)state!).Cancel(), this);
        _roomRegistration = room.UnsafeRegister(static (state, _) => ((VerifyWork)state!).Cancel(), this);
        _queueTimer = clock.CreateTimer(static state => ((VerifyWork)state!).ExpireQueue(), this, queueLimit, Timeout.InfiniteTimeSpan);
    }

    internal VerifyRequest Request { get; }
    internal CancellationToken CancellationToken { get; }
    internal bool UnsafeOutputs { get => _unsafeOutputs; set => _unsafeOutputs = value; }
    internal Task<string> Result => _result.Task;
    internal TimeSpan QueuedAt { get; }
    private TimeSpan QueueDeadline { get; }
    internal bool Settled => Volatile.Read(ref _phase) == _settled;
    internal bool Abandoned => _caller.IsCancellationRequested || _room.IsCancellationRequested;

    internal bool TryStart(TimeSpan runDeadline)
    {
        if (Abandoned) Cancel();
        if (VerifyQueueClock.Now(_clock) >= QueueDeadline) ExpireQueue();
        _runDeadline = runDeadline;
        if (Interlocked.CompareExchange(ref _phase, _running, _queued) != _queued) return false;
        _queueTimer.Dispose();
        return true;
    }

    internal void Complete(string result)
    {
        if (Abandoned) Cancel();
        else if (VerifyQueueClock.Now(_clock) < _runDeadline &&
                 Interlocked.CompareExchange(ref _phase, _settled, _running) == _running)
            _result.SetResult(result);
    }

    internal void BeginCleanup()
    {
        // Reject executor results without releasing the waiter or its sequencing slot.
        if (Interlocked.CompareExchange(ref _phase, _stopping, _running) == _running) Stop();
    }

    internal void Settle(string result)
    {
        if (Abandoned) Cancel();
        else if (Interlocked.Exchange(ref _phase, _settled) != _settled) _result.SetResult(result);
    }

    private void ExpireQueue()
    {
        if (Abandoned) Cancel();
        else if (Interlocked.CompareExchange(ref _phase, _settled, _queued) == _queued)
            _result.SetResult("error: Verification timed out while queued (waiting to start).");
    }

    private void Cancel()
    {
        if (Interlocked.Exchange(ref _phase, _settled) == _settled) return;
        Stop();
        _result.SetCanceled(_caller.IsCancellationRequested ? _caller : _room);
    }

    private void Stop() => _ = ObserveAsync(_stop.CancelAsync());

    internal static async Task ObserveAsync(Task task)
    {
        // A canceled or abandoned delegate has no result channel. Still observe its completion.
        try { await task; }
        catch (Exception) { }
    }

    public void Dispose()
    {
        _queueTimer.Dispose();
        _callerRegistration.Dispose();
        _roomRegistration.Dispose();
    }
}
