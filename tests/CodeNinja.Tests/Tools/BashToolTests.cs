using System.Diagnostics;
using System.Globalization;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class BashToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-bash-" + Guid.NewGuid().ToString("N"));

    public BashToolTests()
    {
        Directory.CreateDirectory(_root);
    }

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

    private static bool IsAlive(int pid)
    {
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
        Assert.Equal($"hi\n{_root}\nexit code: 0", await Run("echo hi; pwd"));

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
        string result = await Run("echo partial; sleep 30 & echo $! > pid; wait", timeout: 1000);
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
        Task<string> run = Run("sleep 30 & echo $! > pid; wait", cancellationToken: cts.Token);
        int pid = await ReadPidAsync("pid");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await AssertGoneAsync(pid);
    }

    /// <summary>A background child holding the output pipes, or a read of the closed stdin, does not keep the call open.</summary>
    [Theory]
    [InlineData("sleep 30 &")]
    [InlineData("cat")]
    public async Task BackgroundHolder_ReturnsPromptly(string command)
    {
        var watch = Stopwatch.StartNew();
        string result = await Run(command, timeout: 10000);
        watch.Stop();

        Assert.Equal("exit code: 0", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task OutputFlood_CaptureIsCapped_WithMarkerBeforeExitCode()
    {
        string result = await Run("yes | head -c 3000000");

        Assert.True(result.Length < 1_100_000, result.Length.ToString(CultureInfo.InvariantCulture));
        Assert.EndsWith("\n[output capped: further output discarded]\nexit code: 0", result);
    }
}
