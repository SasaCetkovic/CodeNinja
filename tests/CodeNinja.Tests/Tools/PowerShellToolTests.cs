using System.Diagnostics;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

/// <summary>
/// <see cref="PowerShellTool"/>: the argv, environment and failure paths run against a stand-in executable on every
/// machine; the <see cref="PwshFactAttribute"/> tests run the real <c>pwsh</c> and skip without it.
/// </summary>
public sealed class PowerShellToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-pwsh-" + Guid.NewGuid().ToString("N"));
    private readonly string _bin = Path.Combine(Path.GetTempPath(), "cn-pwsh-bin-" + Guid.NewGuid().ToString("N"));
    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-pwsh-sess-" + Guid.NewGuid().ToString("N"));

    public PowerShellToolTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_bin);
    }

    public void Dispose()
    {
        foreach (string folder in new[] { _root, _bin, _sessionFolder })
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A bash script standing in for <c>pwsh</c>.</summary>
    private string FakePwsh(string body)
    {
        string path = Path.Combine(_bin, "pwsh");
        File.WriteAllText(path, "#!/bin/bash\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private Task<string> Run(string command, object? timeout = null, string? executable = null, int? capSeconds = null,
        CancellationToken cancellationToken = default)
    {
        var args = new AIFunctionArguments { ["command"] = command };
        if (timeout != null)
        {
            args["timeout"] = timeout;
        }
        return new PowerShellTool(_root, capSeconds, executable ?? PwshFactAttribute.Pwsh ?? "pwsh").ExecuteAsync(args, cancellationToken);
    }

    [Fact]
    public async Task Argv_IsNoProfileNonInteractiveCommand_InProjectRoot_WithNoColor_AndStdinClosed()
    {
        string fake = FakePwsh("""
            printf '<%s>\n' "$@"
            echo "NO_COLOR=${NO_COLOR-unset}"
            pwd
            cat
            exit 4
            """);

        string result = await Run("Write-Output 'a b'; exit 3", timeout: 10000, executable: fake);

        Assert.Equal($"<-NoProfile>\n<-NonInteractive>\n<-Command>\n<Write-Output 'a b'; exit 3>\nNO_COLOR=1\n{_root}\nexit code: 4", result);
    }

    [Fact]
    public async Task Timeout_KillsTree_SharesBashContract()
    {
        string fake = FakePwsh("""
            echo partial
            sleep 30 &
            echo $! > pid
            wait
            """);

        var watch = Stopwatch.StartNew();
        string result = await Run("ignored", timeout: 1000, executable: fake);
        watch.Stop();

        Assert.StartsWith("error: timed out after 1s\npartial", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        await BashToolTests.AssertGoneAsync(await BashToolTests.ReadPidAsync(_root, "pid"));
    }

    [Fact]
    public async Task Cancel_KillsTree_AndThrows()
    {
        string fake = FakePwsh("""
            sleep 30 &
            echo $! > pid
            wait
            """);
        using var cts = new CancellationTokenSource();
        Task<string> run = Run("ignored", executable: fake, cancellationToken: cts.Token);
        int pid = await BashToolTests.ReadPidAsync(_root, "pid");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await BashToolTests.AssertGoneAsync(pid);
    }

    [Fact]
    public async Task MissingExecutable_IsOneErrorLine_NamingTheRequirement()
    {
        string result = await Run("Write-Output hi", executable: Path.Combine(_bin, "no-such-pwsh"));

        Assert.StartsWith("error: cannot run pwsh: ", result);
        Assert.EndsWith(". PowerShell 7.6 or later must be on PATH", result);
        Assert.DoesNotContain('\n', result);
    }

    [Fact]
    public void Create_IsExec_ManagesOwnTimeout_WithBashSchema()
    {
        var tool = new PowerShellTool(_root, null).Create();

        Assert.Equal("PowerShell", tool.Name);
        Assert.Equal("exec", ToolFunction.ToolAccess(tool));
        Assert.False(tool.AdditionalProperties.ContainsKey(ToolFunction.PathArgsKey));
        Assert.True(tool.ManagesOwnTimeout);
        Assert.Equal(new BashTool(_root, null).Create().JsonSchema.GetRawText(), tool.JsonSchema.GetRawText());
        Assert.False(tool.JsonSchema.GetProperty("additionalProperties").GetBoolean());
        Assert.Contains("`pwsh -NoProfile -NonInteractive -Command`", tool.Description);
        Assert.Contains("In edit mode, append `; exit $LASTEXITCODE` when you need a native program's exact exit code.", tool.Description);
        Assert.Contains("up to 600000 ms", tool.Description);
        Assert.Contains("up to 60000 ms", new PowerShellTool(_root, 60).Create().Description);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"command":"Get-Location","timeout":0}""")]
    [InlineData("""{"command":"Get-Location","extra":1}""")]
    public async Task BadArguments_RejectedBySchema(string json)
    {
        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!
            .ToDictionary(kv => kv.Key, kv => (object?)kv.Value);
        var function = new PowerShellTool(_root, null).Create();
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings());

        var result = await invoker.InvokeAsync(new FunctionInvocationContext
        {
            Function = function,
            Arguments = new AIFunctionArguments(args),
            CallContent = new FunctionCallContent("c1", function.Name, args)
        }, CancellationToken.None);

        Assert.StartsWith("error: invalid arguments for PowerShell: ", Assert.IsType<string>(result));
    }

    [PwshFact]
    public async Task Pwsh_Success_ReturnsOutputThenExitCode_InProjectRoot()
    {
        Assert.Equal($"hi\n{_root}\nexit code: 0", await Run("Write-Output hi; (Get-Location).Path"));
    }

    [PwshFact]
    public async Task Pwsh_FailingCmdletLast_PlainErrorText_ExitCode1_NotAnError()
    {
        string result = await Run("Get-Item /nope");

        Assert.Contains("Cannot find path '/nope'", result);
        Assert.DoesNotContain('\u001b', result);
        Assert.EndsWith("\nexit code: 1", result);
        Assert.False(result.StartsWith("error:", StringComparison.Ordinal));
    }

    [PwshFact]
    public async Task Pwsh_ExplicitExit_IsTheExitCode()
    {
        Assert.Equal("x\nexit code: 3", await Run("Write-Output x; exit 3"));
    }

    [PwshFact]
    public async Task Pwsh_NativeExitCode_IsOneUnlessPassedOn()
    {
        Assert.Equal("exit code: 1", await Run("sh -c 'exit 5'"));
        Assert.Equal("exit code: 5", await Run("sh -c 'exit 5'; exit $LASTEXITCODE"));
    }

    [PwshFact]
    public async Task Pwsh_Timeout_ReturnsTimedOut()
    {
        Assert.Equal("error: timed out after 1s", await Run("Start-Sleep 30", timeout: 1000));
    }

    [PwshFact]
    public async Task Pwsh_Timeout_KillsTheProcessTree()
    {
        string result = await Run("sh -c 'echo $$ > pid; exec sleep 30'", timeout: 10000);

        Assert.StartsWith("error: timed out after 10s", result);
        await BashToolTests.AssertGoneAsync(await BashToolTests.ReadPidAsync(_root, "pid"));
    }
}
