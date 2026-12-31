namespace CodeNinja.Cli;

/// <summary>Room-local FIFO batching; the checkout lane spans the shared build and every dependent test.</summary>
internal sealed class VerifyCoordinator : IAsyncDisposable
{
    private const int _capacity = 64;
    private const int _batchSize = 8;
    private const string _timedOut = "Verification timed out while running";
    private const string _noResult = "Verification executor did not provide a result";
    internal static readonly TimeSpan BatchWindow = TimeSpan.FromMilliseconds(300);
    internal static readonly TimeSpan QueueLimit = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan TotalLimit = TimeSpan.FromSeconds(1800);
    internal static readonly TimeSpan CleanupGrace = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly VerifyLane _lane;
    private readonly TimeProvider _clock;
    private readonly Func<IReadOnlyList<VerifyWork>, CancellationToken, Task> _execute;
    private readonly CancellationTokenSource _room = new();
    private readonly LinkedList<VerifyWork> _pending = new();
    private VerifyWork[] _active = [];
    private Task? _pump;

    internal VerifyCoordinator(string root, string sessionFolder, Func<IReadOnlyList<VerifyWork>, CancellationToken, Task> execute, TimeProvider? clock = null)
    {
        _lane = new VerifyLane(root, sessionFolder);
        _execute = execute;
        _clock = clock ?? TimeProvider.System;
    }

    internal Task<string> SubmitAsync(VerifyRequest request, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<string>(cancellationToken);
        if (_room.IsCancellationRequested) return Task.FromCanceled<string>(_room.Token);
        var work = new VerifyWork(request with { Filters = request.Filters.ToArray() }, cancellationToken, _room.Token, _clock, QueueLimit);
        var discarded = new List<VerifyWork>();
        bool admitted;
        lock (_gate)
        {
            Prune(discarded);
            admitted = !_room.IsCancellationRequested && _pending.Count + _active.Count(w => !w.Settled) < _capacity;
            if (admitted)
            {
                _pending.AddLast(work);
                _pump ??= StartPump();
            }
        }
        DisposeAll(discarded);
        if (!admitted)
        {
            work.Settle("error: Verification queue is full (64 waiters per room).");
            work.Dispose();
        }
        return work.Result;
    }

    internal void Close() => _room.Cancel();

    public async ValueTask DisposeAsync()
    {
        Close();
        Task? pump;
        lock (_gate) pump = _pump;
        if (pump is not null) await pump;
    }

    private Task StartPump()
    {
        // Do not run later callers' groups in the first submitter's tool invocation context.
        if (ExecutionContext.IsFlowSuppressed()) return Task.Run(PumpAsync);
        using var flow = ExecutionContext.SuppressFlow();
        return Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            List<VerifyWork> discarded = [];
            VerifyWork? first;
            lock (_gate)
            {
                _active = [];
                Prune(discarded);
                first = _pending.First?.Value;
                if (first is null) _pump = null;
            }
            DisposeAll(discarded);
            if (first is null) return;

            var batchDelay = BatchWindow - (VerifyQueueClock.Now(_clock) - first.QueuedAt);
            if (batchDelay > TimeSpan.Zero)
            {
                try { await Task.Delay(TimeSpan.FromTicks(Math.Min(batchDelay.Ticks, BatchWindow.Ticks)), _clock, _room.Token); }
                catch (OperationCanceledException) when (_room.IsCancellationRequested) { }
            }

            var batch = TakeBatch();
            if (batch.Length > 0) await RunBatchAsync(batch);
        }
    }

    private VerifyWork[] TakeBatch()
    {
        List<VerifyWork> discarded = [];
        lock (_gate)
        {
            Prune(discarded);
            var agents = new HashSet<string>(StringComparer.Ordinal);
            var group = new List<VerifyWork>(_batchSize);
            while (group.Count < _batchSize && _pending.First is { Value: var work } && agents.Add(work.Request.Agent))
            {
                _pending.RemoveFirst();
                group.Add(work);
            }
            _active = group.ToArray();
        }
        DisposeAll(discarded);
        return _active;
    }

    private void Prune(List<VerifyWork> discarded)
    {
        for (var node = _pending.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.Settled)
            {
                discarded.Add(node.Value);
                _pending.Remove(node);
            }
            node = next;
        }
    }

    private async Task RunBatchAsync(VerifyWork[] batch)
    {
        var drained = VerifyWork.ObserveAsync(Task.WhenAll(batch.Select(work => work.Result)));
        using var laneWait = new CancellationTokenSource();
        var fallback = "error: " + _noResult + ".";
        try
        {
            if (drained.IsCompleted) return;
            var acquire = _lane.AcquireAsync(_clock, laneWait.Token);
            if (await Task.WhenAny(acquire, drained) == drained) laneWait.Cancel();
            using var lease = await acquire;
            if (drained.IsCompleted) return;

            lease.MarkDirty();
            var (clean, reason) = await ExecuteAsync(batch, drained);
            if (clean) lease.MarkClean();
            fallback = "error: " + (reason ?? _noResult) + (clean ? "." : "; the output lane remains unsafe.");
        }
        catch (OperationCanceledException) when (laneWait.IsCancellationRequested) { }
        catch (VerifyLane.LaneException ex) { fallback = "error: " + ex.Message; }
        catch (Exception) { fallback = "error: Verification output lane could not be used safely."; }
        finally
        {
            // A deadline releases the tool's sequencing slot only once the lane is clean or quarantined.
            foreach (var work in batch) work.Settle(fallback);
            DisposeAll(batch);
        }
    }

    // The marker can be cleared only if the executor fully stopped and reported no uncertain outputs.
    private async Task<(bool Clean, string? Reason)> ExecuteAsync(VerifyWork[] batch, Task drained)
    {
        var deadline = batch.Where(work => !work.Settled).Select(work => work.QueuedAt).DefaultIfEmpty(VerifyQueueClock.Now(_clock)).Min() + TotalLimit;
        var active = batch.Where(work => work.TryStart(deadline)).ToArray();
        if (active.Length == 0) return (true, null);

        using var alarms = CancellationTokenSource.CreateLinkedTokenSource(_room.Token);
        var remaining = deadline - VerifyQueueClock.Now(_clock);
        if (remaining <= TimeSpan.Zero) return (true, _timedOut);
        var deadlineAlarm = Task.Delay(remaining <= TotalLimit ? remaining : TotalLimit, _clock, alarms.Token);
        var roomAlarm = Task.Delay(Timeout.InfiniteTimeSpan, alarms.Token);
        // No linked registrations or timer: let an abandoned delegate keep using its canceled token.
        var run = new CancellationTokenSource();
        // Keep the pump responsive even if a delegate fails before reaching its first await.
        var execution = Task.Run(() => _room.IsCancellationRequested || active.All(work => work.Settled)
            ? Task.CompletedTask
            : _execute(active, run.Token), run.Token);
        string? reason = null;
        try
        {
            var first = await Task.WhenAny(execution, deadlineAlarm, roomAlarm, drained);
            if (first == drained && !active.Any(work => work.Abandoned))
                first = await Task.WhenAny(execution, deadlineAlarm, roomAlarm);
            if (first != execution)
            {
                reason = first == deadlineAlarm && !_room.IsCancellationRequested ? _timedOut : "Verification stopped while running";
                if (!await FinishCleanupAsync(active, run, execution)) return (false, reason);
            }

            await execution;
            if (VerifyQueueClock.Now(_clock) >= deadline && !_room.IsCancellationRequested) reason = _timedOut;
            return (!active.Any(work => work.UnsafeOutputs), reason);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            return (!active.Any(work => work.UnsafeOutputs), reason);
        }
        catch (Exception)
        {
            return (false, reason == _timedOut ? reason : "Verification executor failed unexpectedly");
        }
        finally { alarms.Cancel(); }
    }

    private async Task<bool> FinishCleanupAsync(VerifyWork[] active, CancellationTokenSource run, Task execution)
    {
        foreach (var work in active) work.BeginCleanup();
        _ = VerifyWork.ObserveAsync(run.CancelAsync());
        // Use a fresh cleanup grace: the room and execution tokens may already be canceled.
        using var grace = new CancellationTokenSource();
        var alarm = Task.Delay(CleanupGrace, _clock, grace.Token);
        var stopped = await Task.WhenAny(execution, alarm) == execution;
        grace.Cancel();
        if (!stopped) _ = VerifyWork.ObserveAsync(execution);
        return stopped;
    }

    private static void DisposeAll(IEnumerable<VerifyWork> work)
    {
        foreach (var item in work) item.Dispose();
    }
}
