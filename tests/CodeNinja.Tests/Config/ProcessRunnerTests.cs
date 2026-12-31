using System.Diagnostics;
using System.Text;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Tests.Session;
using CodeNinja.Tests.Tools;

namespace CodeNinja.Tests.Config;

/// <summary>
///     The one process runner (B2) and the runners built on it: separate capture, capture caps, reader grace, timeouts,
///     cancellation and stdin.
/// </summary>
public sealed class ProcessRunnerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-process-runner-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ProcessStartInfo Bash(string command)
    {
        var start = new ProcessStartInfo(ExecutablePaths.Require(ExecutablePaths.Bash)) { WorkingDirectory = _root };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(command);

        return start;
    }

    [Fact]
    public async Task Run_CapturesStdoutAndStderrSeparately_WithTheExitCode()
    {
        var run = await ProcessRunner.RunAsync(Bash("printf out; printf err >&2; exit 3"));

        Assert.Equal(3, run.ExitCode);
        Assert.Equal("out", run.StandardOutput);
        Assert.Equal("err", run.StandardError);
        Assert.False(run.TimedOut);
        Assert.False(run.StdoutCapped);
        Assert.False(run.StderrCapped);
    }

    [Fact]
    public async Task Run_OutputOverTheCap_KeepsTheFirstCharacters_AndStillCompletes()
    {
        // 300,000 bytes on each stream, far past the pipe buffer: the process only exits because both are drained.
        var run = await ProcessRunner.RunAsync(
            Bash("head -c 300000 /dev/zero | tr '\\0' a; head -c 300000 /dev/zero | tr '\\0' b >&2"),
            new ProcessRunOptions(TimeSpan.FromSeconds(30), 1000));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(new string('a', 1000), run.StandardOutput);
        Assert.Equal(new string('b', 1000), run.StandardError);
        Assert.True(run.StdoutCapped);
        Assert.True(run.StderrCapped);

        // 200,000 bytes of stderr fill its pipe while stdout is still empty; reading stdout first would hang forever.
        var probe = await new DefaultProcessRunner().RunAsync(ExecutablePaths.Require(ExecutablePaths.Bash),
            "-c \"head -c 200000 /dev/zero | tr '\\0' e >&2; echo version 1\"", _root, CancellationToken.None);

        Assert.Equal(0, probe.ExitCode);
        Assert.Equal("version 1\n", probe.StandardOutput);
        Assert.Equal(200_000, probe.StandardError.Length);
    }

    [Fact]
    public async Task Run_ReportsChunkActivityAfterCap_AndKeepsBothEndsOfEachPipe()
    {
        var activity = 0;
        var options = new ProcessRunOptions(TimeSpan.FromSeconds(20), 8)
        {
            TailChars = 4,
            OnOutputActivity = () => Interlocked.Increment(ref activity)
        };
        var result = await ProcessRunner.RunAsync(Bash("printf out1; head -c 81920 /dev/zero; printf out2; (printf err1; head -c 81920 /dev/zero; printf err2) >&2"), options);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("out1out2", result.StandardOutput);
        Assert.Equal("err1err2", result.StandardError);
        Assert.True(result.StdoutCapped && result.StderrCapped);
        Assert.True(activity >= 40); // At most 4096 characters per chunk. Neither pipe has a newline.
        Assert.False(result.CleanupIncomplete);
    }

    [Fact]
    public async Task Run_OptInCancellation_ReturnsCleanupEvidenceInsteadOfThrowing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new ProcessRunOptions(TimeSpan.FromSeconds(20))
        {
            ReportCancellation = true,
            OnOutputActivity = () => ready.TrySetResult()
        };
        var running = ProcessRunner.RunAsync(Bash("printf ready; exec sleep 30"), options, cts.Token);
        await ready.Task.WaitAsync(cts.Token);
        cts.Cancel();
        var result = await running;

        Assert.True(result.Canceled);
        Assert.False(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.False(result.CleanupIncomplete);
        Assert.Equal("ready", result.StandardOutput);
    }

    [Fact]
    public async Task Run_KillWhenCapped_StopsTheProcessAtTheCap()
    {
        var watch = Stopwatch.StartNew();
        var run = await ProcessRunner.RunAsync(Bash("yes"), new ProcessRunOptions(TimeSpan.FromSeconds(30), 10_000, KillWhenCapped: true));

        Assert.True(run.StdoutCapped);
        Assert.False(run.TimedOut);
        Assert.Equal(10_000, run.StandardOutput.Length);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task Run_Timeout_KillsTheTree_AndReportsNoExitCode()
    {
        var marker = Path.Combine(_root, "survived");
        var run = await ProcessRunner.RunAsync(Bash($"echo started; (sleep 2; touch '{marker}') & sleep 30"),
            new ProcessRunOptions(TimeSpan.FromMilliseconds(500)));

        Assert.True(run.TimedOut);
        Assert.Null(run.ExitCode);
        Assert.Equal("started\n", run.StandardOutput);
        // Well past the moment the grandchild would have touched the marker.
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Run_GrandchildHoldingThePipe_ReturnsWithinTheReaderGrace()
    {
        // The shell exits at once; its background child keeps stdout open until released.
        var (run, elapsed) = await BashToolTests.WithPipeHolderAsync(_root, holder =>
            ProcessRunner.RunAsync(Bash($"echo done; {holder}"), new ProcessRunOptions(TimeSpan.FromSeconds(20))));

        Assert.Equal(0, run.ExitCode);
        Assert.False(run.TimedOut);
        Assert.Equal("done\n", run.StandardOutput);
        Assert.True(run.CleanupIncomplete);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"took {elapsed}");
    }

    [Fact]
    public async Task Run_Cancellation_KillsTheTree_AndThrows()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessRunner.RunAsync(Bash("sleep 30"), new ProcessRunOptions(TimeSpan.FromSeconds(60)), cts.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [PlatformFact(Needs.Unix)]
    public async Task Run_CancellationWaitsForExitEvenWhenTheChildHasClosedItsPipes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = Bash("echo $$; exec sleep 30 >/dev/null 2>&1");
        var running = ProcessRunner.RunAsync(command, new ProcessRunOptions(OnStdoutLine: line =>
        {
            ready.TrySetResult(int.Parse(line));
            return ValueTask.CompletedTask;
        }), cts.Token);
        using var child = Process.GetProcessById(await ready.Task.WaitAsync(cts.Token));
        Assert.False(child.HasExited);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.True(child.HasExited);
    }

    [Fact]
    public async Task Run_WithoutStandardInput_ClosesIt()
    {
        var run = await ProcessRunner.RunAsync(Bash("cat; echo eof"), new ProcessRunOptions(TimeSpan.FromSeconds(10)));

        Assert.False(run.TimedOut);
        Assert.Equal("eof\n", run.StandardOutput);

        // Given standard input, it is written and then closed.
        var fed = await ProcessRunner.RunAsync(Bash("cat"),
            new ProcessRunOptions(TimeSpan.FromSeconds(10), StandardInput: Encoding.UTF8.GetBytes("héllo\nworld")));

        Assert.False(fed.TimedOut);
        Assert.Equal("héllo\nworld", fed.StandardOutput);
    }

    [Fact]
    public async Task HookExecutor_TimeoutWithGrandchildHoldingThePipe_ReturnsWithinTheGrace()
    {
        // A daemonised grandchild (orphaned by its subshell, so outside the killed tree) keeps stdout open.
        var (output, elapsed) = await BashToolTests.WithPipeHolderAsync(_root, holder =>
            new DefaultHookProcessExecutor().ExecuteAsync($"( {holder} ); sleep 30", _root, string.Empty, 1));

        Assert.True(output.TimedOut);
        Assert.Equal(-1, output.ExitCode);
        Assert.True(elapsed < TimeSpan.FromSeconds(4), $"took {elapsed}");
    }
}
