using System.Diagnostics;
using System.Globalization;
using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class BashToolTests : IDisposable
{
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-bash-").FullName);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private async Task<string> Run(string command, object? timeout = null, int? capSeconds = null, CancellationToken cancellationToken = default)
    {
        var args = new AIFunctionArguments { ["command"] = command };
        if (timeout != null)
        {
            args["timeout"] = timeout;
        }
        return Assert.IsType<string>(await new BashTool(_root, capSeconds).Create().InvokeAsync(args, cancellationToken));
    }

    internal static bool IsAlive(int pid)
    {
        if (OperatingSystem.IsWindows())
        {
            // The fixture publishes a Win32 PID. Git Bash's kill uses MSYS PIDs instead.
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException) { return false; } // Already gone.
        }

        // `kill -0` succeeds for a zombie too, so check its state in /proc.
        string stat = $"/proc/{pid}/stat";
        if (File.Exists(stat))
        {
            try
            {
                string text = File.ReadAllText(stat);
                char state = text[(text.LastIndexOf(')') + 2)];
                return state != 'Z' && state != 'X';
            }
            catch (IOException)
            {
                return false;
            }
        }

        using var probe = Process.Start(new ProcessStartInfo("bash") { ArgumentList = { "-c", $"kill -0 {pid} 2>/dev/null" } })!;
        probe.WaitForExit();
        return probe.ExitCode == 0;
    }

    internal static async Task AssertGoneAsync(int pid)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (IsAlive(pid) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.False(IsAlive(pid), $"process {pid} is still alive");
    }

    // $! is an MSYS process number on Git Bash. Tests polling a running shell need atomic publication.
    private static readonly string ChildPid = OperatingSystem.IsWindows() ? "$(< /proc/$!/winpid)" : "$!";
    internal static readonly string PublishPid = $"echo {ChildPid} > pid.tmp && mv pid.tmp pid";

    // Let a detached child hold both pipes open, but release it before deleting the test root.
    internal static async Task<(T Result, TimeSpan Elapsed)> WithPipeHolderAsync<T>(string root, Func<string, Task<T>> run)
    {
        try
        {
            // We read the PID only after the launcher exits. Use builtins so detaching under the
            // one-second hook deadline does not also require starting an MSYS mv process.
            long start = Stopwatch.GetTimestamp();
            var result = await run($"(while [[ ! -e release && $SECONDS -lt 30 ]]; do sleep 0.1; done) & echo {ChildPid} > pid");
            return (result, Stopwatch.GetElapsedTime(start));
        }
        finally
        {
            int pid;
            try
            {
                pid = await ReadPidAsync(root, "pid");
                Assert.True(IsAlive(pid), $"pipe holder {pid} exited before release");
            }
            finally
            {
                File.WriteAllText(Path.Combine(root, "release"), string.Empty);
            }
            await AssertGoneAsync(pid);
        }
    }

    private Task<int> ReadPidAsync(string file) => ReadPidAsync(_root, file);

    internal static async Task<int> ReadPidAsync(string root, string file)
    {
        string path = Path.Combine(root, file);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid))
            {
                return pid;
            }
            await Task.Delay(20);
        }
        throw new TimeoutException("pid file not written");
    }

    [Fact]
    public async Task Success_ReturnsOutputThenExitCode_InProjectRoot()
    {
        string pwd = OperatingSystem.IsWindows() ? "cygpath -aw ." : "pwd";
        Assert.Equal($"hi\n{_root}\nexit code: 0", await Run($"echo hi; {pwd}"));

        // Stderr is captured too, and a non-zero exit is the command's result, not a tool error.
        string failed = await Run("echo out; echo err >&2; exit 3");
        Assert.Contains("out\n", failed);
        Assert.Contains("err\n", failed);
        Assert.EndsWith("\nexit code: 3", failed);
        Assert.False(failed.StartsWith("error:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Timeout_KillsTree_ReturnsErrorWithPartialOutput()
    {
        var watch = Stopwatch.StartNew();
        string result = await Run(ShellTimeoutTests.Child, timeout: 1000);
        watch.Stop();

        Assert.StartsWith("error: timed out after 1s\npartial", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        await AssertGoneAsync(await ReadPidAsync("pid"));
    }

    [Fact]
    public async Task Timeout_CappedBySetting()
    {
        var watch = Stopwatch.StartNew();
        string result = await Run("echo partial; sleep 30", timeout: 600000, capSeconds: 1);
        watch.Stop();

        Assert.StartsWith("error: timed out after 1s\npartial", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task Cancel_KillsTree_AndThrows()
    {
        using var cts = new CancellationTokenSource();
        Task<string> run = Run(ShellTimeoutTests.Child, cancellationToken: cts.Token);
        int pid;
        try
        {
            pid = await ReadPidAsync("pid");
            Assert.True(IsAlive(pid), $"child {pid} exited before cancellation");
        }
        finally
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        await AssertGoneAsync(pid);
    }

    /// <summary>A background child holding the output pipes, or a read of the closed stdin, does not keep the call open.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackgroundHolder_ReturnsPromptly(bool holdPipes)
    {
        string result;
        TimeSpan elapsed;
        if (holdPipes)
        {
            (result, elapsed) = await WithPipeHolderAsync(_root, command => Run(command, timeout: 10000));
        }
        else
        {
            long start = Stopwatch.GetTimestamp();
            result = await Run("cat", timeout: 10000);
            elapsed = Stopwatch.GetElapsedTime(start);
        }

        Assert.Equal("exit code: 0", result);
        Assert.True(elapsed < TimeSpan.FromSeconds(5), elapsed.ToString());
    }

    [Fact]
    public async Task OutputFlood_CaptureIsCapped_WithMarkerBeforeExitCode()
    {
        string result = await Run("yes | head -c 3000000");

        Assert.True(result.Length < 1_100_000, result.Length.ToString(CultureInfo.InvariantCulture));
        Assert.EndsWith("\n[output capped: further output discarded]\nexit code: 0", result);
    }
}
