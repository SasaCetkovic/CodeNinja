using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

public sealed class VerifyBatchTests : IDisposable
{
    private const string _compilerError = "src/Example.cs(4,17): error CS1002: ; expected [Example.csproj]";
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-batch-").FullName);
    private readonly ManualTimeProvider _clock = new();
    private readonly List<VerifyObservation> _observations = [];
    private readonly MutationRoom _mutations;
    private readonly List<string?> _tests = [];
    private int _builds;
    private string Source => Path.Combine(_root, "src", "Example.cs");
    private string Binary => Path.Combine(_root, "src", "bin", "Debug", "net11.0", "Example.dll");

    public VerifyBatchTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Binary)!);
        File.WriteAllText(Path.Combine(_root, "Example.slnx"), "<Solution><Project Path=\"src/Example.csproj\" /></Solution>");
        File.WriteAllText(Path.Combine(_root, "Other.slnx"), "not the configured solution");
        File.WriteAllText(Path.Combine(_root, "src", "Example.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Source, "before");
        File.WriteAllText(Binary, "binary");
        _mutations = MutationRoom.Open(_root);
    }

    [Fact]
    public async Task SharedBuildReportsEveryParticipantBeforeReleasingAnyResultAndBlocksAllFiltersOnFailure()
    {
        using var build = Work(new("main", false, []));
        var prematurelySettled = false;
        using var test = Work(new VerifyRequest("peer", true, ["A", "B"], FollowEdits: true)
        {
            Observed = observation =>
            {
                _observations.Add(observation);
                prematurelySettled = build.Settled;
            }
        });
        await RunAsync(Batch(_ => new(false, _compilerError) { BuildFailed = true }), build, test);
        Assert.False(prematurelySettled);
        Assert.Equal(1, _builds);
        Assert.Empty(_tests);
        Assert.Equal(2, _observations.Count);
        Assert.Same(_observations[0], _observations[1]);
        Assert.False(_observations[0].Passed);
        Assert.True(_observations[0].Requesters.SetEquals(["main", "peer"]));
        Assert.Contains("src/Example.cs", _observations[0].Source.Files.Keys);
        Assert.StartsWith("error: failed B1 shared", await build.Result);
        Assert.StartsWith("error: blocked T1, T2 · build B1 shared", await test.Result);
        Assert.Contains("live observation L1", await test.Result);
        Assert.Contains("0 tests started", await test.Result);
        Assert.Contains(_compilerError, await test.Result);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task NoNotificationOrRetryForNonCompilerFailureTimeoutOrUnsafeCleanup(bool exited, bool unsafeCleanup)
    {
        using var test = Work(new("peer", true, [], FollowEdits: true));
        await RunAsync(Batch(_ => new(false, exited ? "restore error" : "timeout\n" + _compilerError, unsafeCleanup) { BuildFailed = exited }), test);
        Assert.Equal(1, _builds);
        Assert.Empty(_observations);
        Assert.Empty(_tests);
        Assert.Equal(unsafeCleanup, test.UnsafeOutputs);
        Assert.StartsWith("error: blocked", await test.Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildDriftSplitsFollowersAtMostOnceWithBothObservationIds(bool driftAgain)
    {
        using var first = Work(new("first", true, ["A"]));
        using var follower = Work(new("second", true, ["B"], FollowEdits: true));
        await RunAsync(Batch(_ =>
        {
            if (_builds == 1 || driftAgain) File.WriteAllText(Source, "change" + _builds);
            return _builds == 1 ? new(false, _compilerError) { BuildFailed = true } : new(true, "built");
        }), first, follower);
        Assert.Equal(2, _builds);
        Assert.Contains("superseded during build", await first.Result);
        Assert.DoesNotContain(_compilerError, await first.Result);
        Assert.DoesNotContain("B2", await first.Result);
        Assert.Contains("B1 / L1", await follower.Result);
        Assert.Contains("B2 single · live observation L2", await follower.Result);
        if (driftAgain)
        {
            Assert.Empty(_tests);
            Assert.Empty(_observations);
            Assert.StartsWith("error: blocked", await follower.Result);
        }
        else
        {
            Assert.Equal("B", Assert.Single(_tests));
            Assert.Equal("second", Assert.Single(Assert.Single(_observations).Requesters));
            Assert.StartsWith("passed T2", await follower.Result);
        }
    }

    [Fact]
    public async Task NativeGenerationInvalidatesEvenWhenTheBytesAreUnchanged()
    {
        using var build = Work(new("main", false, []));
        await RunAsync(Batch(_ =>
        {
            var call = BeginEdit();
            call.FinishMutation!(call);
            return new(true, "built");
        }), build);
        Assert.Empty(_observations);
        Assert.Contains("superseded during build", await build.Result);
    }

    [Fact]
    public async Task PersistentNativeWriteAndInvalidInputsNeverLaunchOrPoisonTheLane()
    {
        using var build = Work(new("main", false, []));
        var initial = _clock.GetUtcNow();
        var call = BeginEdit();
        try { await RunAsync(Batch(), build); }
        finally { call.FinishMutation!(call); }
        Assert.Equal(TimeSpan.FromSeconds(2), _clock.GetUtcNow() - initial);
        Assert.Contains("workspace changing", await build.Result);
        File.Delete(Path.Combine(_root, "Example.slnx"));
        using var next = Work(new("main", false, []));
        await RunAsync(Batch(), next);
        Assert.StartsWith("error: live verification unavailable", await next.Result);
        Assert.DoesNotContain("observation", await next.Result);
        Assert.False(next.UnsafeOutputs);
        Assert.Equal(0, _builds);
    }

    [Fact]
    public async Task TestFailuresAreIndependentAndLaterSubmissionsNeverReuseSuccess()
    {
        using var first = Work(new("first", true, ["A", "B"]));
        using var second = Work(new("second", true, []));
        var batch = Batch(test: (filter, _) => filter == "A" ? new(false, "1 failed\ndetails") : new(true, "2 passed"));
        await RunAsync(batch, first, second);
        Assert.Equal(new string?[] { "A", "B", null }, _tests);
        Assert.StartsWith("error: failed T1", await first.Result);
        Assert.Contains("T2 B · passed", await first.Result);
        Assert.StartsWith("passed T3 · build B1 shared", await second.Result);
        Assert.Contains("2 passed", await second.Result);
        using var later = Work(new("main", true, []));
        await RunAsync(batch, later);
        Assert.Equal(2, _builds);
        Assert.StartsWith("passed T4 · build B2 single", await later.Result);
    }

    [Theory]
    [InlineData("source", "checkout changed")]
    [InlineData("artifacts", "build artifacts changed")]
    [InlineData("cleanup", "output lane unsafe")]
    public async Task DriftOrUnsafeCleanupDuringTestRetainsPreviousResultsAndStopsAllConsumers(string cause, string reason)
    {
        using var previous = Work(new("first", true, ["A"]));
        using var current = Work(new("second", true, ["B", "C"], FollowEdits: true));
        using var later = Work(new("third", true, []));
        await RunAsync(Batch(test: (filter, _) =>
        {
            if (filter != "B") return new(true, "passed");
            if (cause == "cleanup") return new(false, "not reaped", UnsafeOutputs: true);
            File.WriteAllText(cause == "source" ? Source : Binary, "changed");
            return new(true, "passed");
        }), previous, current, later);
        Assert.Equal(1, _builds);
        Assert.Equal(new string?[] { "A", "B" }, _tests);
        Assert.StartsWith("passed T1", await previous.Result);
        Assert.StartsWith("error: inconclusive T2", await current.Result);
        Assert.Contains(reason, await current.Result);
        Assert.Contains("T3 C · deferred", await current.Result);
        Assert.Equal(cause == "cleanup", current.UnsafeOutputs);
        Assert.StartsWith("error: blocked T4", await later.Result);
        Assert.Contains(reason, await later.Result);
    }

    [Fact]
    public async Task FirstConsumerChecksArtifactsAgainstBuildBeforeLaunch()
    {
        using var test = Work(new VerifyRequest("peer", true, []) { Observed = _ => File.WriteAllText(Binary, "changed") });
        await RunAsync(Batch(), test);
        Assert.Empty(_tests);
        Assert.Contains("build artifacts changed", await test.Result);
    }

    [Fact]
    public async Task CancelingACallerStopsOnlyItsOwnTests()
    {
        using var early = new CancellationTokenSource();
        using var active = new CancellationTokenSource();
        using var first = Work(new("first", true, ["A"]), early.Token);
        using var second = Work(new("second", true, ["B", "C"]), active.Token);
        using var last = Work(new("last", true, []));
        await RunAsync(Batch(group =>
        {
            early.Cancel();
            Assert.False(group.IsCancellationRequested);
            return new(true, "built");
        }, (filter, own) =>
        {
            if (filter == "B")
            {
                active.Cancel();
                Assert.True(SpinWait.SpinUntil(() => own.IsCancellationRequested, TimeSpan.FromSeconds(5)));
                return new(false, "canceled", Canceled: true);
            }
            Assert.False(own.IsCancellationRequested);
            return new(true, "passed");
        }), first, second, last);
        Assert.True(first.Result.IsCanceled);
        Assert.True(second.Result.IsCanceled);
        Assert.Equal(new string?[] { "B", null }, _tests);
        Assert.StartsWith("passed T4", await last.Result);
    }

    private NativeFileCall BeginEdit()
    {
        Assert.Null(_mutations.Bind("other").TryBegin(Source, EditTool.Name, null, out var call));
        return Assert.IsType<NativeFileCall>(call);
    }

    private VerifyBatch Batch(Func<CancellationToken, VerifyExecution>? build = null, Func<string?, CancellationToken, VerifyExecution>? test = null) =>
        new(_root, "Example.slnx", new SensitiveFiles(_root), _mutations)
        {
            Clock = _clock,
            Build = token =>
            {
                _builds++;
                return Task.FromResult(build?.Invoke(token) ?? new VerifyExecution(true, "built"));
            },
            Test = (filter, token) =>
            {
                _tests.Add(filter);
                return Task.FromResult(test?.Invoke(filter, token) ?? new VerifyExecution(true, "1 passed"));
            }
        };

    private VerifyWork Work(VerifyRequest request, CancellationToken cancellationToken = default)
    {
        var work = new VerifyWork(request with { Observed = request.Observed ?? _observations.Add }, cancellationToken, default, _clock, VerifyCoordinator.QueueLimit);
        Assert.True(work.TryStart(work.QueuedAt + VerifyCoordinator.TotalLimit));
        return work;
    }

    private async Task RunAsync(VerifyBatch batch, params VerifyWork[] group)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = batch.ExecuteAsync(group, timeout.Token);
        while (!run.IsCompleted)
        {
            if (_clock.NextDueIn is { } delay) _clock.Advance(delay);
            else await Task.WhenAny(run, Task.Delay(1, timeout.Token));
            timeout.Token.ThrowIfCancellationRequested();
        }
        await run;
        Assert.All(group, work => Assert.True(work.Settled));
    }

    public void Dispose()
    {
        _mutations.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
