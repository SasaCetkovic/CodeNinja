using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public sealed class VerifyLaneTests : IDisposable
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);
    private readonly string _sandbox = Directory.CreateTempSubdirectory("cn-verify-lane-").FullName;
    private readonly ManualTimeProvider _clock = new();
    private string Root => Path.Combine(_sandbox, "checkout");
    private string Store => Path.Combine(_sandbox, "state");
    private string LockPath => Path.Combine(Store, VerifyLane.LockFile);
    private string Marker => Path.Combine(Store, VerifyLane.DirtyFile);

    public VerifyLaneTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Store);
    }

    [Fact]
    public async Task SameCheckoutAcrossStoresSerializesAndOneWaiterCanCancel()
    {
        using var cancel = new CancellationTokenSource();
        var firstLane = new VerifyLane(Root, Store);
        var secondLane = new VerifyLane(Path.Combine(Root, "."), Path.Combine(_sandbox, "other-state"));
        Task<VerifyLane.Lease> waiting;
        using (var first = await firstLane.AcquireAsync(_clock, default).WaitAsync(_wait))
        {
            first.MarkDirty();
            Assert.True(File.Exists(Marker));
            var canceled = secondLane.AcquireAsync(_clock, cancel.Token);
            waiting = secondLane.AcquireAsync(_clock, default);
            Assert.False(canceled.IsCompleted);
            Assert.False(waiting.IsCompleted);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(_wait));
            Assert.False(waiting.IsCompleted);
            first.MarkClean();
        }
        using var second = await waiting.WaitAsync(_wait);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task ExclusiveFileContentionWaitsWithCancelableBackoff()
    {
        var lane = new VerifyLane(Root, Store);
        using var stop = new CancellationTokenSource();
        using (var heldExternally = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = lane.AcquireAsync(_clock, stop.Token);
            Assert.False(blocked.IsCompleted);
            Assert.Equal(TimeSpan.FromMilliseconds(25), _clock.NextDueIn);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.WaitAsync(_wait));
        }
        using var lease = await lane.AcquireAsync(_clock, default).WaitAsync(_wait);
        Assert.True(File.Exists(LockPath));
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task ExistingDirtyMarkerPreventsLaunchUntilTheOperatorClearsIt()
    {
        File.WriteAllBytes(Marker, []);
        var lane = new VerifyLane(Root, Store);
        var rejected = await Assert.ThrowsAsync<VerifyLane.LaneException>(() => lane.AcquireAsync(_clock, default).WaitAsync(_wait));
        Assert.Contains("removing verify.dirty", rejected.Message);
        Assert.True(File.Exists(Marker));
        File.Delete(Marker);
        using var lease = await lane.AcquireAsync(_clock, default).WaitAsync(_wait);
    }

    [Fact]
    public async Task UnsafeLockIsNotRetriedOrModified()
    {
        Directory.CreateDirectory(LockPath);
        var lane = new VerifyLane(Root, Store);
        var rejected = await Assert.ThrowsAsync<VerifyLane.LaneException>(() => lane.AcquireAsync(_clock, default).WaitAsync(_wait));
        Assert.Contains("Unsafe verification lock file", rejected.Message);
        Assert.Equal(0, _clock.Waiting);
        Assert.True(Directory.Exists(LockPath));
    }

    public void Dispose() => Directory.Delete(_sandbox, recursive: true);
}
