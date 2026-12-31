using System.Collections.Concurrent;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

public sealed class VerifySnapshotBatchTests
{
    private const string _input = "input.txt";
    private const string _artifact = "artifact.bin";
    private const string _original = "original source";
    private const string _edited = "edited source";
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task UnchangedLateFollowerSharesBuildAndWarmCallsRunFreshTestsUntilRoomDisposal()
    {
        var compile = new FirstRunGate();
        await using var sandbox = new Sandbox { BeforeBuild = compile.PauseAsync };
        File.WriteAllText(Path.Combine(sandbox.Root, _artifact), "live output");
        var leader = sandbox.TestAsync("leader");
        await compile.Entered.WaitAsync(_wait);
        var follower = sandbox.TestAsync("follower");
        compile.Release();

        var firstResults = await Task.WhenAll(leader, follower).WaitAsync(_wait);
        AssertTest(firstResults[0], "B1 shared", 1, _original);
        AssertTest(firstResults[1], "B1 shared", 2, _original);
        var warm = await sandbox.TestAsync("leader").WaitAsync(_wait);
        AssertTest(warm, "B2 single", 3, _original);
        Assert.Contains("· reused B1", warm);
        Assert.Equal(3, sandbox.TestsStarted);
        var mirror = Assert.Single(sandbox.BuildRoots);
        Assert.Null(ProjectPaths.TryRelative(sandbox.Root, mirror));
        Assert.True(Directory.Exists(mirror));
        Assert.Equal("live output", File.ReadAllText(Path.Combine(sandbox.Root, _artifact)));

        await sandbox.DisposeAsync();
        Assert.False(Directory.Exists(mirror));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckoutEditDuringBuildOrTestReturnsHistoricalPassAndDoesNotServeChangedLateRequest(bool duringTest)
    {
        var pause = new FirstRunGate();
        await using var sandbox = new Sandbox
        {
            BeforeBuild = duringTest ? null : pause.PauseAsync,
            DuringTest = duringTest ? pause.PauseAsync : null
        };
        var originalId = await sandbox.LiveSnapshotIdAsync();
        var leader = sandbox.TestAsync("leader");
        await pause.Entered.WaitAsync(_wait);
        File.WriteAllText(Path.Combine(sandbox.Root, _input), _edited);
        var editedId = await sandbox.LiveSnapshotIdAsync();
        var follower = sandbox.TestAsync("follower");
        pause.Release();

        var historical = await leader.WaitAsync(_wait);
        AssertTest(historical, "B1 single", 1, _original);
        Assert.Contains($"snapshot S{originalId} · superseded", historical);
        var current = await follower.WaitAsync(_wait);
        AssertTest(current, "B2 single", 2, _edited);
        Assert.NotEqual(originalId, editedId);
        Assert.Contains($"snapshot S{editedId} · current", current);
        Assert.DoesNotContain("· reused", current);
        AssertMirrorReplaced(sandbox);
    }

    [Theory]
    [InlineData(_input)]
    [InlineData(_artifact)]
    [InlineData("build identity")]
    public async Task PrivateDriftOrChangedIdentityInvalidatesWarmBuild(string change)
    {
        await using var sandbox = new Sandbox();
        AssertTest(await sandbox.TestAsync("agent").WaitAsync(_wait), "B1 single", 1, _original);
        var mirror = Assert.Single(sandbox.BuildRoots);
        if (change == "build identity") sandbox.Identity = "recipe-v2";
        else File.WriteAllText(Path.Combine(mirror, change), _edited);

        var rebuilt = await sandbox.TestAsync("agent").WaitAsync(_wait);
        AssertTest(rebuilt, "B2 single", 2, _original);
        Assert.DoesNotContain("· reused", rebuilt);
        AssertMirrorReplaced(sandbox);
    }

    [Fact]
    public async Task UnidentifiedBuildCanBeTestedButCannotBeReused()
    {
        await using var sandbox = new Sandbox { Identity = null };
        AssertTest(await sandbox.TestAsync("agent").WaitAsync(_wait), "B1 single", 1, _original);
        var second = await sandbox.TestAsync("agent").WaitAsync(_wait);
        AssertTest(second, "B2 single", 2, _original);
        Assert.DoesNotContain("· reused", second);
        AssertMirrorReplaced(sandbox);
    }

    [Theory]
    [InlineData(_input, "private snapshot inputs changed")]
    [InlineData(_artifact, "private build artifacts changed")]
    public async Task ConsumerTamperingMakesItsPassInconclusiveAndBlocksTheNextConsumer(string path, string reason)
    {
        var compile = new FirstRunGate();
        await using var sandbox = new Sandbox
        {
            BeforeBuild = compile.PauseAsync,
            DuringTest = (mirror, number, _) =>
            {
                if (number == 1) File.WriteAllText(Path.Combine(mirror, path), _edited);
                return Task.CompletedTask;
            }
        };
        var leader = sandbox.TestAsync("leader");
        await compile.Entered.WaitAsync(_wait);
        var follower = sandbox.TestAsync("follower");
        compile.Release();

        var results = await Task.WhenAll(leader, follower).WaitAsync(_wait);
        Assert.StartsWith("error: inconclusive T1 · build B1 shared", results[0]);
        Assert.Contains(reason, results[0]);
        Assert.StartsWith("error: blocked T2 · build B1 shared", results[1]);
        Assert.Contains("0 tests started", results[1]);
        Assert.Contains(reason, results[1]);
        Assert.Equal(1, sandbox.TestsStarted);

        var retry = await sandbox.TestAsync("leader").WaitAsync(_wait);
        AssertTest(retry, "B2 single", 2, _original);
        Assert.DoesNotContain("· reused", retry);
        AssertMirrorReplaced(sandbox);
    }

    [Theory]
    [InlineData(false, "build command failed")]
    [InlineData(true, "Missing or empty required Verify output")]
    public async Task FailedBuildOrMissingArtifactBlocksTestsAndIsNotReused(bool passed, string reason)
    {
        await using var sandbox = new Sandbox
        {
            FirstBuildWithoutArtifact = new VerifyExecution(passed, passed ? "built" : "build command failed") { BuildFailed = !passed }
        };
        var blocked = await sandbox.TestAsync("agent").WaitAsync(_wait);
        Assert.StartsWith("error: blocked T1", blocked);
        Assert.Contains("0 tests started", blocked);
        Assert.Contains(reason, blocked);
        Assert.Equal(0, sandbox.TestsStarted);

        var retry = await sandbox.TestAsync("agent").WaitAsync(_wait);
        AssertTest(retry, "B2 single", 1, _original);
        AssertMirrorReplaced(sandbox);
    }

    [Fact]
    public async Task BuildWithNoInferredArtifactsRunsAgainEvenWhenReuseDefaultsToEnabled()
    {
        await using var sandbox = new Sandbox(inferOutputs: true) { FirstBuildWithoutArtifact = new VerifyExecution(true, "check completed") };
        Assert.StartsWith("passed B1", await sandbox.BuildAsync().WaitAsync(_wait));
        var rebuilt = await sandbox.BuildAsync().WaitAsync(_wait);
        Assert.StartsWith("passed B2", rebuilt);
        Assert.DoesNotContain("reused", rebuilt);
        AssertMirrorReplaced(sandbox);
        Assert.Contains("reused B2", await sandbox.BuildAsync().WaitAsync(_wait));
    }

    [Fact]
    public async Task IdentityChangeDuringCompilationCannotPublishBuild()
    {
        var compile = new FirstRunGate();
        await using var sandbox = new Sandbox { BeforeBuild = compile.PauseAsync };
        var first = sandbox.TestAsync("agent");
        await compile.Entered.WaitAsync(_wait);
        sandbox.Identity = "recipe-v2";
        compile.Release();

        var blocked = await first.WaitAsync(_wait);
        Assert.StartsWith("error: blocked T1", blocked);
        Assert.Contains("recipe identity changed during compilation", blocked);
        Assert.Equal(0, sandbox.TestsStarted);
        AssertTest(await sandbox.TestAsync("agent").WaitAsync(_wait), "B2 single", 1, _original);
        AssertMirrorReplaced(sandbox);
    }

    private static void AssertTest(string result, string build, int run, string input)
    {
        Assert.StartsWith("passed T", result);
        Assert.Contains($"· build {build} · snapshot S", result);
        Assert.Contains($"run {run}: {input}", result);
    }

    private static void AssertMirrorReplaced(Sandbox sandbox) => Assert.Collection(sandbox.BuildRoots,
        old => Assert.False(Directory.Exists(old)),
        replacement => Assert.NotEqual(sandbox.BuildRoots.First(), replacement));

    private sealed class FirstRunGate
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Entered => _entered.Task;

        internal Task PauseAsync(string _, int number, CancellationToken token)
        {
            if (number != 1) return Task.CompletedTask;
            _entered.SetResult();
            return _release.Task.WaitAsync(token);
        }

        internal void Release() => _release.SetResult();
    }

    private sealed class Sandbox : IAsyncDisposable
    {
        private static readonly VerifyToolSettings _settings = new(VerifyToolSettings.Snapshot, Recipe: new()
        {
            Inputs = [_input], Outputs = [_artifact], Build = ["fixture-build"], Test = ["fixture-test"], Reuse = true
        });

        private readonly string _folder = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("verify-snapshot-batch-").FullName);
        private readonly SessionChat _chat;
        private readonly ChatRoom _room;
        private readonly MutationRoom _mutations;
        private readonly SensitiveFiles _sensitive;
        private readonly VerifySession _session;
        private int _builds;
        private int _tests;
        private bool _disposed;

        internal string Root { get; }
        internal ConcurrentQueue<string> BuildRoots { get; } = new();
        internal int TestsStarted => Volatile.Read(ref _tests);
        internal string? Identity { get; set; } = "recipe-v1";
        internal Func<string, int, CancellationToken, Task>? BeforeBuild { get; init; }
        internal Func<string, int, CancellationToken, Task>? DuringTest { get; init; }
        internal VerifyExecution? FirstBuildWithoutArtifact { get; init; }

        internal Sandbox(bool inferOutputs = false)
        {
            Root = Path.Combine(_folder, "checkout");
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, _input), _original);
            _chat = new SessionChat(_folder, "test", new SessionChatLimits(4000, 0, 20));
            _room = new ChatRoom(_chat, 0, default);
            _mutations = MutationRoom.Open(Root, _room.Claims.Owner);
            _room.CoordinatedFiles = _mutations;
            _sensitive = new SensitiveFiles(Root);
            var settings = inferOutputs ? new VerifyToolSettings(VerifyToolSettings.Snapshot, Recipe: new() { Build = ["fixture-build"] }) : _settings;
            var batch = new VerifyBatch(Root, settings, _sensitive, _mutations, null)
            {
                Snapshot = new VerifySnapshot(Root, settings, _sensitive, _mutations, null) { CreateRunner = mirror => new Runner(this, mirror) }
            };
            _session = new VerifySession(_room, Root, _folder, batch, (_, _, _, _) => { });
        }

        internal Task<string> BuildAsync() => _session.SubmitAsync(new VerifyRequest("builder", Test: false, Filters: []), default);
        internal Task<string> TestAsync(string agent) => _session.SubmitAsync(new VerifyRequest(agent, Test: true, Filters: []), default);

        internal async Task<string> LiveSnapshotIdAsync() => (await new VerifySnapshotFiles(Root, _settings, _sensitive).CaptureAsync(null, default)).Id;

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await _session.DisposeAsync();
            await _room.Scheduler.CloseAsync();
            _mutations.Dispose();
            _chat.Dispose();
            Directory.Delete(_folder, recursive: true);
        }

        private sealed class Runner(Sandbox owner, string mirror) : IVerifyRunner
        {
            public async Task<VerifyExecution> BuildAsync(CancellationToken cancellationToken)
            {
                var number = Interlocked.Increment(ref owner._builds);
                owner.BuildRoots.Enqueue(mirror);
                if (owner.BeforeBuild is { } pause) await pause(mirror, number, cancellationToken);
                if (number == 1 && owner.FirstBuildWithoutArtifact is { } noArtifact) return noArtifact;
                File.WriteAllText(Path.Combine(mirror, _artifact), File.ReadAllText(Path.Combine(mirror, _input)));
                return new VerifyExecution(true, "built");
            }

            public async Task<VerifyExecution> TestAsync(string? filter, CancellationToken cancellationToken)
            {
                var number = Interlocked.Increment(ref owner._tests);
                var artifact = File.ReadAllText(Path.Combine(mirror, _artifact));
                if (owner.DuringTest is { } action) await action(mirror, number, cancellationToken);
                return new VerifyExecution(true, $"run {number}: {artifact}");
            }

            public Task<string?> IdentityAsync(CancellationToken cancellationToken) => Task.FromResult(owner.Identity);
        }
    }
}
