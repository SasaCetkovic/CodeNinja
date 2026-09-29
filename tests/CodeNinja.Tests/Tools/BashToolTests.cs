using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class BashToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-bash-" + Guid.NewGuid().ToString("N"));
    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-bash-sess-" + Guid.NewGuid().ToString("N"));

    public BashToolTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        if (Directory.Exists(_sessionFolder)) Directory.Delete(_sessionFolder, recursive: true);
    }

    private Task<string> Run(string command, object? timeout = null, int? capSeconds = null, CancellationToken cancellationToken = default)
    {
        var args = new AIFunctionArguments { ["command"] = command };
        if (timeout != null)
        {
            args["timeout"] = timeout;
        }
        return new BashTool(_root, capSeconds).ExecuteAsync(args, cancellationToken);
    }

    private ToolInvoker CreateInvoker(int maxResultChars = 10000, int timeoutSeconds = 120) =>
        new(_sessionFolder, "sess-1", new ToolSettings(MaxResultChars: maxResultChars, TimeoutSeconds: timeoutSeconds));

    private static FunctionInvocationContext Context(AIFunction function, string callId, IDictionary<string, object?> args) =>
        new()
        {
            Function = function,
            Arguments = new AIFunctionArguments(args),
            CallContent = new FunctionCallContent(callId, function.Name, args)
        };

    internal static bool IsAlive(int pid)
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
        string result = await Run("echo hi; pwd");

        Assert.Equal($"hi\n{_root}\nexit code: 0", result);
    }

    [Fact]
    public async Task StderrAndNonzeroExit_BothStreams_NotAnError()
    {
        string result = await Run("echo out; echo err >&2; exit 3");

        Assert.Contains("out", result);
        Assert.Contains("err", result);
        Assert.EndsWith("\nexit code: 3", result);
        Assert.False(result.StartsWith("error:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoOutput_ReturnsOnlyExitCode()
    {
        Assert.Equal("exit code: 0", await Run("true"));
    }

    [Fact]
    public async Task OutputWithoutTrailingNewline_ExitCodeOnOwnLine()
    {
        Assert.Equal("x\nexit code: 0", await Run("printf x"));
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
    public async Task Timeout_FractionalSeconds_FormattedInvariantly()
    {
        string result = await Run("sleep 30", timeout: JsonSerializer.SerializeToElement(500));

        Assert.Equal("error: timed out after 0.5s", result);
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

    [Fact]
    public async Task BackgroundHolder_ReturnsPromptly()
    {
        var watch = Stopwatch.StartNew();
        string result = await Run("sleep 30 &");
        watch.Stop();

        Assert.Equal("exit code: 0", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task StdinRead_ReturnsPromptly()
    {
        var watch = Stopwatch.StartNew();
        string result = await Run("cat", timeout: 10000);
        watch.Stop();

        Assert.Equal("exit code: 0", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"command":"true","timeout":0}""")]
    [InlineData("""{"command":"true","timeout":-5}""")]
    [InlineData("""{"command":"true","extra":1}""")]
    public async Task BadArguments_RejectedBySchema(string json)
    {
        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!
            .ToDictionary(kv => kv.Key, kv => (object?)kv.Value);

        var result = await CreateInvoker().InvokeAsync(Context(new BashTool(_root, null).Create(), "c1", args), CancellationToken.None);

        Assert.StartsWith("error: invalid arguments for Bash: ", Assert.IsType<string>(result));
    }

    [Fact]
    public async Task OutputFlood_CaptureIsCapped_WithMarkerBeforeExitCode()
    {
        string result = await Run("yes | head -c 3000000");

        Assert.True(result.Length < 1_100_000, result.Length.ToString(CultureInfo.InvariantCulture));
        Assert.EndsWith("\n[output capped: further output discarded]\nexit code: 0", result);
    }

    [Fact]
    public async Task OutputFlood_UntilTimeout_CappedPartialOutput()
    {
        string result = await Run("yes", timeout: 1500);

        Assert.StartsWith("error: timed out after 1.5s\n", result);
        Assert.True(result.Length < 1_100_000, result.Length.ToString(CultureInfo.InvariantCulture));
        Assert.EndsWith("[output capped: further output discarded]", result);
    }

    [Fact]
    public async Task HugeCapAndTimeout_DoNotOverflowCancelAfter()
    {
        string result = await Run("true", timeout: 1e15, capSeconds: int.MaxValue);

        Assert.Equal("exit code: 0", result);
    }

    [Fact]
    public void Description_ReflectsCap()
    {
        var tool = new BashTool(_root, 60).Create();

        Assert.Contains("up to 60000 ms", tool.Description);
        Assert.Contains("time out after 60000 ms", tool.Description);
        Assert.Contains("up to 600000 ms", new BashTool(_root, BashToolSettings.DefaultTimeoutSeconds).Create().Description);
    }
}
