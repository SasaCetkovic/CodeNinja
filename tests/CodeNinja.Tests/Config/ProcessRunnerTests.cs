using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;

namespace CodeNinja.Tests.Config;

/// <summary>
///     The one process runner (B2) and the runners built on it: capture caps, reader grace, timeouts, cancellation,
///     stdin and line callbacks.
/// </summary>
public sealed class ProcessRunnerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-process-runner-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ProcessStartInfo Bash(string command)
    {
        var start = new ProcessStartInfo("bash") { WorkingDirectory = _root };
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
    public async Task Run_MergeOutput_PutsBothStreamsIntoStdout()
    {
        var run = await ProcessRunner.RunAsync(Bash("echo one; sleep 0.1; echo two >&2"), new ProcessRunOptions(MergeOutput: true));

        Assert.Equal("one\ntwo\n", run.StandardOutput);
        Assert.Equal(string.Empty, run.StandardError);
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
    public async Task Run_KillWhenCapped_StderrPastTheCap_NeitherKillsNorCaps()
    {
        var run = await ProcessRunner.RunAsync(Bash("head -c 5000 /dev/zero | tr '\\0' e >&2; sleep 0.3; echo done"),
            new ProcessRunOptions(TimeSpan.FromSeconds(30), 1000, KillWhenCapped: true));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("done\n", run.StandardOutput);
        Assert.False(run.StdoutCapped);
        Assert.True(run.StderrCapped);
        Assert.Equal(new string('e', 1000), run.StandardError);
    }

    [Fact]
    public async Task Run_TimeoutTooLongForATimer_ThrowsBeforeTheProcessStarts()
    {
        var marker = Path.Combine(_root, "started");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            ProcessRunner.RunAsync(Bash($"touch '{marker}'"), new ProcessRunOptions(TimeSpan.FromDays(60))));

        await Task.Delay(500);
        Assert.False(File.Exists(marker));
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
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Run_GrandchildHoldingThePipe_ReturnsWithinTheReaderGrace()
    {
        // The shell exits at once; its background child keeps stdout open for 8 s.
        var watch = Stopwatch.StartNew();
        var run = await ProcessRunner.RunAsync(Bash("echo done; sleep 8 &"), new ProcessRunOptions(TimeSpan.FromSeconds(20)));

        Assert.Equal(0, run.ExitCode);
        Assert.False(run.TimedOut);
        Assert.Equal("done\n", run.StandardOutput);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task Run_ReaderAbandonedAfterTheGrace_StopsReading_SoALaterLineNeverReachesTheCallback()
    {
        // The shell exits at once; its background child holds stdout open and prints a line after the reader grace.
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var watch = Stopwatch.StartNew();
        var run = await ProcessRunner.RunAsync(Bash("(sleep 2; echo late) & echo early"), new ProcessRunOptions(
            TimeSpan.FromSeconds(20),
            OnStdoutLine: line =>
            {
                lines.Enqueue(line);

                return ValueTask.CompletedTask;
            }));

        Assert.Equal("early\n", run.StandardOutput);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"the run waited for the late line: {watch.Elapsed}");

        // Well past the moment the late line is written.
        await Task.Delay(TimeSpan.FromSeconds(4) - watch.Elapsed);
        Assert.Equal(["early"], lines);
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

    [Fact]
    public async Task Run_StandardInput_IsWrittenThenClosed()
    {
        var run = await ProcessRunner.RunAsync(Bash("cat"),
            new ProcessRunOptions(StandardInput: Encoding.UTF8.GetBytes("héllo\nworld")));

        Assert.Equal("héllo\nworld", run.StandardOutput);
    }

    [Fact]
    public async Task Run_WithoutStandardInput_ClosesIt()
    {
        var run = await ProcessRunner.RunAsync(Bash("cat; echo eof"), new ProcessRunOptions(TimeSpan.FromSeconds(10)));

        Assert.False(run.TimedOut);
        Assert.Equal("eof\n", run.StandardOutput);
    }

    [Fact]
    public async Task Run_LineCallbacks_SeeEveryLine_PastTheCap()
    {
        var stdout = new List<string>();
        var stderr = new List<string>();
        var run = await ProcessRunner.RunAsync(Bash("printf 'a\\nb\\r\\nc'; echo x >&2"), new ProcessRunOptions(
            MaxCapturedChars: 0,
            OnStdoutLine: line =>
            {
                stdout.Add(line);

                return ValueTask.CompletedTask;
            },
            OnStderrLine: line =>
            {
                stderr.Add(line);

                return ValueTask.CompletedTask;
            }));

        Assert.Equal(["a", "b", "c"], stdout);
        Assert.Equal(["x"], stderr);
        Assert.Equal(string.Empty, run.StandardOutput);
        Assert.True(run.StdoutCapped);
    }

    [Fact]
    public async Task Run_FailingLineCallback_KillsTheProcess_AndRethrows()
    {
        var watch = Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => ProcessRunner.RunAsync(Bash("echo first; sleep 30"),
            new ProcessRunOptions(OnStdoutLine: _ => throw new InvalidDataException("bad line"))));

        Assert.Equal("bad line", ex.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task Run_MissingExecutable_ThrowsWin32Exception()
    {
        await Assert.ThrowsAsync<Win32Exception>(() =>
            ProcessRunner.RunAsync(new ProcessStartInfo("cn-no-such-binary-" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public async Task DefaultProcessRunner_LargeStderrBeforeStdout_DoesNotDeadlock()
    {
        // 200,000 bytes of stderr fill its pipe while stdout is still empty; reading stdout first would hang forever.
        var result = await new DefaultProcessRunner(TimeSpan.FromSeconds(30)).RunAsync("bash",
            "-c \"head -c 200000 /dev/zero | tr '\\0' e >&2; echo version 1\"", _root, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("version 1\n", result.StandardOutput);
        Assert.Equal(200_000, result.StandardError.Length);
    }

    [Fact]
    public async Task DefaultProcessRunner_Hang_IsATimeoutFailure()
    {
        var watch = Stopwatch.StartNew();
        var result = await new DefaultProcessRunner(TimeSpan.FromMilliseconds(500)).RunAsync("bash", "-c \"sleep 30\"", _root,
            CancellationToken.None);

        Assert.Equal(-1, result.ExitCode);
        Assert.Equal(string.Empty, result.StandardOutput);
        Assert.Equal("bash timed out after 0.5 seconds", result.StandardError);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task HookExecutor_FloodedOutput_KeepsTheFirstMillionCharactersOfEachStream()
    {
        var output = await new DefaultHookProcessExecutor().ExecuteAsync(
            "head -c 1500000 /dev/zero | tr '\\0' o; head -c 1200000 /dev/zero | tr '\\0' e >&2; exit 0",
            _root, string.Empty, 60);

        Assert.Equal(0, output.ExitCode);
        Assert.False(output.TimedOut);
        Assert.Equal(new string('o', 1_000_000), output.Stdout);
        Assert.Equal(new string('e', 1_000_000), output.Stderr);
    }

    [Fact]
    public async Task HookExecutor_TimeoutWithGrandchildHoldingThePipe_ReturnsWithinTheGrace()
    {
        // A daemonised grandchild (orphaned by its subshell, so outside the killed tree) keeps stdout open for 8 s.
        var watch = Stopwatch.StartNew();
        var output = await new DefaultHookProcessExecutor().ExecuteAsync(
            "(sleep 8 &); sleep 30", _root, string.Empty, 1);

        Assert.True(output.TimedOut);
        Assert.Equal(-1, output.ExitCode);
        Assert.Equal("Hook timed out after 1 seconds", output.Stderr);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task HookExecutor_StdinPayload_EndsWithALineBreak()
    {
        var output = await new DefaultHookProcessExecutor().ExecuteAsync("cat", _root, "{\"a\":1}", 10);

        Assert.Equal(0, output.ExitCode);
        Assert.Equal("{\"a\":1}\n", output.Stdout);
    }
}
