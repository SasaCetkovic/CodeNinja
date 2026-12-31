using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public sealed class VerifyCoordinatorTests : IDisposable
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);
    private readonly string _sandbox = Directory.CreateTempSubdirectory("cn-verify-queue-").FullName;
    private readonly ManualTimeProvider _clock = new();
    private string Root => Path.Combine(_sandbox, "checkout");
    private string Store => Path.Combine(_sandbox, "state");
    private string Marker => Path.Combine(Store, VerifyLane.DirtyFile);

    [Fact]
    public async Task FifoBatchesTakeEightAndLateCallsDoNotJoinTheRunningGroup()
    {
        var first = Signal<string[]>();
        var second = Signal<string[]>();
        var release = Signal<bool>();
        int calls = 0;
        await using var coordinator = New(async (batch, token) =>
        {
            var agents = batch.Select(w => w.Request.Agent).ToArray();
            if (Interlocked.Increment(ref calls) == 1)
            {
                first.SetResult(agents);
                await release.Task.WaitAsync(token);
            }
            else second.SetResult(agents);
            foreach (var work in batch) work.Complete(work.Request.Agent);
        });

        var names = Enumerable.Range(0, 9).Select(i => "agent-" + i).ToArray();
        var results = names.Select(name => Submit(coordinator, name)).ToArray();
        await WaitUntilAsync(() => _clock.NextDueIn == VerifyCoordinator.BatchWindow);
        _clock.Advance(TimeSpan.FromMilliseconds(299));
        Assert.False(first.Task.IsCompleted);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(names[..8], await first.Task.WaitAsync(_wait));
        var late = Submit(coordinator, "late");
        Assert.False(second.Task.IsCompleted);
        release.SetResult(true);
        Assert.Equal(new[] { names[8], "late" }, await second.Task.WaitAsync(_wait));
        Assert.Equal(names, await Task.WhenAll(results).WaitAsync(_wait));
        Assert.Equal("late", await late.WaitAsync(_wait));
    }

    [Fact]
    public async Task SameAgentDoesNotCoalesceOrLetLaterInvokersJumpAhead()
    {
        var groups = new List<string[]>();
        await using var coordinator = New((batch, _) =>
        {
            groups.Add(batch.Select(w => w.Request.Agent).ToArray());
            foreach (var item in batch) item.Complete("ok");
            return Task.CompletedTask;
        });
        var calls = new[] { Submit(coordinator, "one"), Submit(coordinator, "one"), Submit(coordinator, "two") };
        await AdvanceBatchAsync();
        await Task.WhenAll(calls).WaitAsync(_wait);
        Assert.Collection(groups, group => Assert.Equal(new[] { "one" }, group), group => Assert.Equal(new[] { "one", "two" }, group));
    }

    [Fact]
    public async Task CancelingOneActiveWaiterStopsItsTokenButNotTheSharedBuild()
    {
        using var cancel = new CancellationTokenSource();
        var started = Signal<bool>();
        var oneCanceled = Signal<bool>();
        var releaseSibling = Signal<bool>();
        await using var coordinator = New(async (batch, group) =>
        {
            Assert.Equal(2, batch.Count);
            started.SetResult(true);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, batch[0].CancellationToken); }
            catch (OperationCanceledException) when (batch[0].CancellationToken.IsCancellationRequested) { }
            oneCanceled.SetResult(!group.IsCancellationRequested);
            await releaseSibling.Task.WaitAsync(group);
            batch[1].Complete("ok");
        });
        try
        {
            var first = Submit(coordinator, "one", cancel.Token);
            var second = Submit(coordinator, "two");
            await AdvanceBatchAsync();
            await started.Task.WaitAsync(_wait);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(_wait));
            Assert.True(await oneCanceled.Task.WaitAsync(_wait));
            Assert.False(second.IsCompleted);
            releaseSibling.SetResult(true);
            Assert.Equal("ok", await second.WaitAsync(_wait));
        }
        finally { releaseSibling.TrySetResult(true); }
    }

    [Fact]
    public async Task CancelingLastDependentCancelsGroupAndWaitsForCleanExit()
    {
        using var cancel = new CancellationTokenSource();
        var started = Signal<bool>();
        var stopped = Signal<bool>();
        await using var coordinator = New(async (_, group) =>
        {
            try
            {
                started.SetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, group);
            }
            finally { stopped.SetResult(group.IsCancellationRequested); }
        });
        var call = Submit(coordinator, "one", cancel.Token);
        await AdvanceBatchAsync();
        await started.Task.WaitAsync(_wait);
        Assert.True(File.Exists(Marker));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(_wait));
        Assert.True(await stopped.Task.WaitAsync(_wait));
        await coordinator.DisposeAsync().AsTask().WaitAsync(_wait);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task WaitersExpireWhileAnotherGroupRunsAndRoomCapacityIsBounded()
    {
        var started = Signal<bool>();
        await using var coordinator = New(async (_, token) =>
        {
            started.SetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var active = Submit(coordinator, "active");
        await AdvanceBatchAsync();
        await started.Task.WaitAsync(_wait);
        var pending = Enumerable.Range(0, 63).Select(i => Submit(coordinator, "pending-" + i)).ToArray();
        Assert.Contains("queue is full", await Submit(coordinator, "overflow").WaitAsync(_wait));
        _clock.Advance(VerifyCoordinator.QueueLimit);
        Assert.All(await Task.WhenAll(pending).WaitAsync(_wait), result => Assert.Contains("timed out while queued", result));
        Assert.False(active.IsCompleted);
        coordinator.Close();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(_wait));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Submit(coordinator, "closed"));
    }

    [Fact]
    public async Task IpcContentionConsumesTheSameQueueBudgetAndNeverRunsTheExecutor()
    {
        Directory.CreateDirectory(Store);
        using var holder = new FileStream(Path.Combine(Store, VerifyLane.LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        await using var coordinator = New((_, _) => throw new InvalidOperationException("Blocked lane must not launch."));
        var call = Submit(coordinator, "waiting");
        await AdvanceBatchAsync();
        await WaitUntilAsync(() => _clock.NextDueIn == TimeSpan.FromMilliseconds(25));
        _clock.Advance(VerifyCoordinator.QueueLimit - VerifyCoordinator.BatchWindow);
        Assert.Contains("timed out while queued", await call.WaitAsync(_wait));
        await coordinator.DisposeAsync().AsTask().WaitAsync(_wait);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task DeadlineWaitsForExecutorCleanupAndTheCleanLaneBeforeReturning()
    {
        var started = Signal<bool>();
        var cleaning = Signal<bool>();
        var cleaned = Signal<bool>();
        await using var coordinator = New(async (_, token) =>
        {
            try
            {
                started.SetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                cleaning.SetResult(true);
                await cleaned.Task;
            }
        });
        try
        {
            var call = Submit(coordinator, "slow");
            await AdvanceBatchAsync();
            await started.Task.WaitAsync(_wait);
            _clock.Advance(VerifyCoordinator.TotalLimit - VerifyCoordinator.BatchWindow);
            await cleaning.Task.WaitAsync(_wait);
            Assert.False(call.IsCompleted);
            Assert.True(File.Exists(Marker));

            cleaned.SetResult(true);
            Assert.Equal("error: Verification timed out while running.", await call.WaitAsync(_wait));
            Assert.False(File.Exists(Marker));
        }
        finally { cleaned.TrySetResult(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadlineOrCloseBoundsAnUncooperativeExecutorAndKeepsDirtyMarker(bool close)
    {
        var started = Signal<bool>();
        var release = Signal<bool>();
        var coordinator = New(async (batch, _) =>
        {
            started.SetResult(true);
            await release.Task;
            batch[0].Complete("ignored late success");
        });
        try
        {
            var call = Submit(coordinator, "slow");
            await AdvanceBatchAsync();
            await started.Task.WaitAsync(_wait);
            if (close)
            {
                coordinator.Close();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(_wait));
            }
            else _clock.Advance(VerifyCoordinator.TotalLimit - VerifyCoordinator.BatchWindow);

            // Advance only after the cleanup timer is armed so the fake clock can't miss it.
            await WaitUntilAsync(() => _clock.NextDueIn == VerifyCoordinator.CleanupGrace);
            if (!close) Assert.False(call.IsCompleted);
            Assert.True(File.Exists(Marker));
            using var stopWaiting = new CancellationTokenSource();
            var contender = new VerifyLane(Root, Store).AcquireAsync(_clock, stopWaiting.Token);
            try
            {
                Assert.False(contender.IsCompleted);
                var drain = close ? coordinator.DisposeAsync().AsTask() : null;
                if (drain is not null) Assert.False(drain.IsCompleted);
                _clock.Advance(VerifyCoordinator.CleanupGrace);
                if (!close)
                    Assert.Equal("error: Verification timed out while running; the output lane remains unsafe.", await call.WaitAsync(_wait));
                await (drain ?? coordinator.DisposeAsync().AsTask()).WaitAsync(_wait);
                Assert.True(File.Exists(Marker));

                var rejected = await Assert.ThrowsAsync<VerifyLane.LaneException>(() => contender.WaitAsync(_wait));
                Assert.Contains("Confirm all build/test processes", rejected.Message);
            }
            finally { stopWaiting.Cancel(); }
        }
        finally
        {
            release.TrySetResult(true);
            await coordinator.DisposeAsync().AsTask().WaitAsync(_wait);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DelegateFailureOrMissingResultSettlesWaitersAndProtectsUncertainOutputs(bool throws, bool flag)
    {
        await using var coordinator = New((batch, _) =>
        {
            batch[0].UnsafeOutputs = flag;
            return throws ? Task.FromException(new InvalidOperationException("fake failure")) : Task.CompletedTask;
        });
        var call = Submit(coordinator, "one");
        await AdvanceBatchAsync();
        string result = await call.WaitAsync(_wait);
        Assert.Contains(throws ? "failed unexpectedly" : "did not provide", result);
        await coordinator.DisposeAsync().AsTask().WaitAsync(_wait);
        Assert.Equal(throws || flag, File.Exists(Marker));
    }

    [Theory]
    [InlineData(2, false)] // The cutoff excludes requests arriving during revalidation.
    [InlineData(3, true)]  // A repeated agent blocks the rest of the queue.
    [InlineData(8, false)] // Only seven more callers fit.
    public async Task SnapshotJoinsOnlyEligibleFifoPrefixWhileLiveCheckoutIsBusy(int count, bool repeat)
    {
        Directory.CreateDirectory(Root);
        using var live = await new VerifyLane(Root, Store).AcquireAsync(_clock, default);
        live.MarkDirty();
        var started = Signal<IReadOnlyList<VerifyWork>>();
        var release = Signal<IReadOnlyList<VerifyWork>>();
        int runs = 0;
        await using var coordinator = New(async (group, token) =>
        {
            var run = Interlocked.Increment(ref runs);
            if (run == 1)
            {
                started.SetResult(group);
                var joined = await release.Task.WaitAsync(token);
                foreach (var work in joined) work.Complete("joined");
            }
            foreach (var work in group) work.Complete($"build {run}");
        }, snapshot: true);

        var lead = Submit(coordinator, "lead");
        await AdvanceBatchAsync();
        var active = await started.Task.WaitAsync(_wait);
        var names = Enumerable.Range(1, count).Select(i => repeat && i == 2 ? "lead" : $"agent-{i}").ToArray();
        var calls = names.Select(name => Submit(coordinator, name)).ToArray();
        var take = coordinator.CaptureFollowers(active);
        var late = Submit(coordinator, "too-late");
        var followers = take();
        var fit = repeat ? 1 : Math.Min(count, 7);
        Assert.Equal(names[..fit], followers.Select(work => work.Request.Agent));
        Assert.Empty(take());
        _clock.Advance(VerifyCoordinator.BatchWindow);
        Assert.Equal(1, Volatile.Read(ref runs));
        release.SetResult(followers);
        Assert.Equal("build 1", await lead.WaitAsync(_wait));
        var results = await Task.WhenAll(calls).WaitAsync(_wait);
        Assert.All(results[..fit], result => Assert.Equal("joined", result));
        Assert.All(results[fit..], result => Assert.Equal("build 2", result));
        Assert.Equal("build 2", await late.WaitAsync(_wait));
        Assert.True(File.Exists(Marker));
        live.MarkClean();
    }

    [Fact]
    public async Task SnapshotFollowersKeepQueueExpiryAndIndependentCancellation()
    {
        using var leadStop = new CancellationTokenSource();
        using var followerStop = new CancellationTokenSource();
        using var pendingStop = new CancellationTokenSource();
        var started = Signal<IReadOnlyList<VerifyWork>>();
        var stopped = Signal<bool>();
        await using var coordinator = New(async (group, token) =>
        {
            started.SetResult(group);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { stopped.SetResult(token.IsCancellationRequested); }
        }, snapshot: true);
        var lead = Submit(coordinator, "lead", leadStop.Token);
        await AdvanceBatchAsync();
        var active = await started.Task.WaitAsync(_wait);
        var expired = Submit(coordinator, "expired");
        _clock.Advance(VerifyCoordinator.QueueLimit - TimeSpan.FromSeconds(1));
        var pending = Submit(coordinator, "pending", pendingStop.Token);
        var follower = Submit(coordinator, "follower", followerStop.Token);
        var take = coordinator.CaptureFollowers(active);
        pendingStop.Cancel();
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains("timed out while queued", await expired.WaitAsync(_wait));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(_wait));
        var joined = Assert.Single(take());
        Assert.Equal("follower", joined.Request.Agent);
        leadStop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lead.WaitAsync(_wait));
        _clock.Advance(VerifyCoordinator.QueueLimit);
        Assert.False(stopped.Task.IsCompleted);
        Assert.False(joined.CancellationToken.IsCancellationRequested);
        Assert.False(follower.IsCompleted);
        followerStop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follower.WaitAsync(_wait));
        Assert.True(await stopped.Task.WaitAsync(_wait));
        await coordinator.DisposeAsync().AsTask().WaitAsync(_wait);
        Assert.False(coordinator.UnsafeOutputs);
        Assert.False(Directory.Exists(Store));
    }

    [Fact]
    public async Task SnapshotCannotReviveACanceledCompilationDuringRevalidation()
    {
        using var cancel = new CancellationTokenSource();
        var started = Signal<IReadOnlyList<VerifyWork>>();
        var release = Signal<bool>();
        var runs = 0;
        await using var coordinator = New(async (group, token) =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                started.SetResult(group);
                await release.Task.WaitAsync(token);
                return;
            }
            foreach (var work in group) work.Complete("fresh");
        }, snapshot: true);
        var lead = Submit(coordinator, "lead", cancel.Token);
        await AdvanceBatchAsync();
        var active = await started.Task.WaitAsync(_wait);
        var pending = Submit(coordinator, "pending");
        var take = coordinator.CaptureFollowers(active);
        _clock.Advance(VerifyCoordinator.BatchWindow);
        cancel.Cancel();
        Assert.Empty(take());
        release.SetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lead.WaitAsync(_wait));
        Assert.Equal("fresh", await pending.WaitAsync(_wait));
        Assert.False(coordinator.UnsafeOutputs);
    }

    [Fact]
    public async Task SnapshotDeadlineIncludesFollowersAndQuarantinesAnAbandonedMirror()
    {
        var started = Signal<IReadOnlyList<VerifyWork>>();
        var release = Signal<bool>();
        var runs = 0;
        await using var coordinator = New(async (group, _) =>
        {
            Interlocked.Increment(ref runs);
            started.SetResult(group);
            await release.Task;
        }, snapshot: true);
        try
        {
            var lead = Submit(coordinator, "lead");
            await AdvanceBatchAsync();
            var active = await started.Task.WaitAsync(_wait);
            _clock.Advance(TimeSpan.FromMinutes(1));
            var follower = Submit(coordinator, "follower");
            var joined = Assert.Single(coordinator.CaptureFollowers(active)());
            _clock.Advance(VerifyCoordinator.TotalLimit - VerifyCoordinator.BatchWindow - TimeSpan.FromMinutes(1));
            await WaitUntilAsync(() => _clock.NextDueIn == VerifyCoordinator.CleanupGrace);
            Assert.True(joined.CancellationToken.IsCancellationRequested);
            joined.Complete("ignored");
            Assert.False(follower.IsCompleted);
            var pending = Submit(coordinator, "waiting");
            _clock.Advance(VerifyCoordinator.CleanupGrace);
            Assert.Contains("timed out while running", await lead.WaitAsync(_wait));
            Assert.Equal(await lead, await follower.WaitAsync(_wait));
            Assert.Contains("unsafe", await pending.WaitAsync(_wait));
            Assert.True(coordinator.UnsafeOutputs);
            Assert.Contains("unsafe", await Submit(coordinator, "next").WaitAsync(_wait));
            await coordinator.DisposeAsync().AsTask().WaitAsync(_wait);
            Assert.Equal(1, runs);
            Assert.False(Directory.Exists(Store));
        }
        finally { release.TrySetResult(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotExecutorExceptionOrUnsafeFollowerStopsFurtherUse(bool throws)
    {
        var started = Signal<IReadOnlyList<VerifyWork>>();
        var finish = Signal<bool>();
        await using var coordinator = New(async (group, token) =>
        {
            started.SetResult(group);
            await finish.Task.WaitAsync(token);
            if (throws) throw new InvalidOperationException();
        }, snapshot: true);
        var lead = Submit(coordinator, "lead");
        await AdvanceBatchAsync();
        var active = await started.Task.WaitAsync(_wait);
        var follower = Submit(coordinator, "follower");
        var joined = Assert.Single(coordinator.CaptureFollowers(active)());
        joined.UnsafeOutputs = !throws;
        var pending = Submit(coordinator, "next");
        finish.SetResult(true);
        Assert.Contains(throws ? "failed unexpectedly" : "unsafe", await lead.WaitAsync(_wait));
        Assert.Equal(await lead, await follower.WaitAsync(_wait));
        Assert.Contains("unsafe", await pending.WaitAsync(_wait));
        Assert.True(coordinator.UnsafeOutputs);
        Assert.False(Directory.Exists(Store));
    }

    private VerifyCoordinator New(Func<IReadOnlyList<VerifyWork>, CancellationToken, Task> execute, bool snapshot = false)
    {
        Directory.CreateDirectory(Root);
        return new VerifyCoordinator(Root, Store, execute, _clock, snapshot);
    }

    private static Task<string> Submit(VerifyCoordinator coordinator, string agent, CancellationToken token = default) =>
        coordinator.SubmitAsync(new VerifyRequest(agent, Test: true, Filters: []), token);

    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task AdvanceBatchAsync()
    {
        await WaitUntilAsync(() => _clock.NextDueIn == VerifyCoordinator.BatchWindow);
        _clock.Advance(VerifyCoordinator.BatchWindow);
    }

    private static async Task WaitUntilAsync(Func<bool> ready)
    {
        using var watchdog = new CancellationTokenSource(_wait);
        while (!ready()) await Task.Delay(1, watchdog.Token);
    }

    public void Dispose() => Directory.Delete(_sandbox, recursive: true);
}
