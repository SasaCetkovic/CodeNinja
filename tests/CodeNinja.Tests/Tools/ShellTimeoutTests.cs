using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Tools;

public sealed class ShellTimeoutTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-shell-timeout-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(null, null, 120_000)]
    [InlineData(30, null, 30_000)]
    [InlineData(null, "0.00001", 1)]
    [InlineData(null, "0.5", 1)]
    [InlineData(null, "1000.25", 1_001)]
    [InlineData(30, "30000.25", 30_000)]
    [InlineData(null, "2000", 2_000)]
    [InlineData(null, "300000", 300_000)]
    [InlineData(null, "900000", 600_000)]
    [InlineData(30, "1e100", 30_000)]
    [InlineData(int.MaxValue, "1e100", 4_294_967_294L)]
    public void EffectiveMilliseconds_UseTheSelectedShellCap(int? capSeconds, string? timeout, double expected)
    {
        var args = new AIFunctionArguments();
        if (timeout != null) args["timeout"] = JsonElement.Parse(timeout);

        Assert.Equal(expected, ShellProcess.EffectiveTimeoutMs(args,
            capSeconds ?? BashToolSettings.DefaultTimeoutSeconds, BashToolSettings.DefaultCallTimeoutMs));
        Assert.Equal(expected, ShellProcess.EffectiveTimeoutMs(args,
            capSeconds ?? ZshToolSettings.DefaultTimeoutSeconds, ZshToolSettings.DefaultCallTimeoutMs));
        Assert.Equal(expected, ShellProcess.EffectiveTimeoutMs(args,
            capSeconds ?? PowerShellToolSettings.DefaultTimeoutSeconds, PowerShellToolSettings.DefaultCallTimeoutMs));
    }

    [Theory]
    [InlineData(Shells.Bash, null, 30, 600_000L, 120_000)]
    [InlineData(Shells.PowerShell, 30, null, 600_000L, 120_000)]
    [InlineData(Shells.Bash, 30, 90, 30_000L, 30_000)]
    [InlineData(Shells.PowerShell, 90, 30, 30_000L, 30_000)]
    [InlineData(Shells.Bash, int.MaxValue, 30, 4_294_967_294L, 120_000)]
    [InlineData(Shells.PowerShell, 30, int.MaxValue, 4_294_967_294L, 120_000)]
    public void BuiltIn_AdvertisesOnlyItsOwnCapAndDefault(string shell, int? bash, int? powerShell, long capMs, int defaultMs)
    {
        var tools = new ToolSettings(TimeoutSeconds: 1, Bash: new(bash), PowerShell: new(powerShell), Shell: shell);
        var tool = Assert.IsType<ToolFunction>(BuiltInTools.Create(_root, new Settings(Tools: tools))
            .Single(t => t.Name == BuiltInTools.ShellToolName(tools)));

        var timeout = tool.JsonSchema.GetProperty("properties").GetProperty("timeout");
        Assert.Equal("number", timeout.GetProperty("type").GetString());
        Assert.Equal(0, timeout.GetProperty("exclusiveMinimum").GetInt32());
        Assert.Contains("milliseconds", timeout.GetProperty("description").GetString());
        Assert.Contains($"up to {capMs} ms", tool.Description);
        Assert.Contains($"time out after {defaultMs} ms", tool.Description);
        Assert.True(tool.ManagesOwnTimeout);
    }

    // Run the same fixture commands via both handlers even on hosts without pwsh.
    private ToolFunction Shell(string name, int? capSeconds = null)
    {
        if (name == BashTool.Name) return new BashTool(_root, capSeconds).Create();
        string fake = TestScripts.WriteExecutable(Path.Combine(_root, "pwsh"), "#!/bin/bash\nexec /bin/bash -c \"$4\"\n");
        return new PowerShellTool(_root, capSeconds, fake).Create();
    }

    private async Task<string> InvokeAsync(ToolFunction shell, AIFunctionArguments args, CancellationToken token = default)
    {
        var invoker = new ToolInvoker(_root, "test", new ToolSettings(TimeoutSeconds: 1), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance);
        var context = new FunctionInvocationContext { Function = shell, Arguments = args, CallContent = new FunctionCallContent("call", shell.Name) };
        return Assert.IsType<string>(await invoker.InvokeAsync(context, token));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("\"1000\"")]
    [InlineData("\"slow\"")]
    public async Task InvalidOverride_DoesNotStartAnyShell(string json)
    {
        var args = new AIFunctionArguments { ["command"] = "echo ran > marker", ["timeout"] = JsonElement.Parse(json) };
        foreach (var shell in new[] { Shell(BashTool.Name), new ZshTool(_root, null).Create(), Shell(PowerShellTool.Name) })
        {
            Assert.StartsWith($"error: invalid arguments for {shell.Name}: /timeout:", await InvokeAsync(shell, args));
            // Direct calls bypass the invoker's schema check and first resolve the executable.
            if (shell.Name == ZshTool.Name && ExecutablePaths.Find(ExecutablePaths.Zsh) is null) continue;
            var direct = await shell.InvokeAsync(args, CancellationToken.None);
            Assert.False(File.Exists(Path.Combine(_root, "marker")), shell.Name);
            Assert.StartsWith("error: timeout", Assert.IsType<string>(direct));
        }
    }

    [Fact]
    public async Task SubMillisecondOverride_ReportsTheWholeMillisecondTimer()
    {
        var args = new AIFunctionArguments { ["command"] = "while ((SECONDS < 5)); do :; done", ["timeout"] = JsonElement.Parse("0.00001") };
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal("error: timed out after 0.001s", await InvokeAsync(Shell(BashTool.Name), args, guard.Token));
        if (ExecutablePaths.Find(ExecutablePaths.Pwsh) is { } pwsh)
        {
            args["command"] = "Start-Sleep -Seconds 5";
            Assert.Equal("error: timed out after 0.001s", await InvokeAsync(new PowerShellTool(_root, null, pwsh).Create(), args, guard.Token));
        }
    }

    [Fact]
    public Task Bash_HugeOverrideAndCap_StartWithAValidTimer() =>
        AssertTimerAcceptedAsync(Shell(BashTool.Name, int.MaxValue));

    [Fact]
    public Task PowerShell_HugeOverrideAndCap_StartWithAValidTimer() =>
        AssertTimerAcceptedAsync(Shell(PowerShellTool.Name, int.MaxValue));

    private async Task AssertTimerAcceptedAsync(ToolFunction shell)
    {
        var args = new AIFunctionArguments { ["command"] = "echo ok", ["timeout"] = JsonElement.Parse("1e100") };
        Assert.Equal("ok\nexit code: 0", await InvokeAsync(shell, args));
    }

    // MSYS exec can orphan an external sleep. Keep the child in Bash on Windows.
    internal static readonly string Child = "echo partial; "
        + (OperatingSystem.IsWindows() ? "coproc { read -r -t 30; }; " : "sleep 30 & ")
        + BashToolTests.PublishPid + "; wait";

    [Fact]
    public Task Bash_UsesShellCapInsteadOfGenericTimeout() =>
        AssertTimeoutAsync(Shell(BashTool.Name, capSeconds: 2), Child);

    private ToolFunction PowerShellWithChild(int? capSeconds = null) =>
        new PowerShellTool(_root, capSeconds, PowerShellToolTests.ChildHost(_root)).Create();

    [Fact]
    public Task PowerShell_UsesShellCapInsteadOfGenericTimeout() =>
        AssertTimeoutAsync(PowerShellWithChild(capSeconds: 2), PowerShellToolTests.WaitChild);

    [Fact]
    public Task PowerShell_CancellationIsNotATimeout() =>
        AssertCanceledAsync(PowerShellWithChild(), PowerShellToolTests.WaitChild);

    [ZshFact(unixOnly: true)]
    public Task Zsh_UsesShellCapKillsTreeAndReturnsPartialOutput() =>
        AssertTimeoutAsync(new ZshTool(_root, 2).Create(), Child);

    [ZshFact(unixOnly: true)]
    public Task Zsh_CancellationKillsTree() =>
        AssertCanceledAsync(new ZshTool(_root, null).Create(), Child);

    [PwshFact]
    public Task Pwsh_TimeoutKillsTreeAndReturnsPartialOutput() =>
        AssertTimeoutAsync(new PowerShellTool(_root, 2, PwshFactAttribute.Pwsh).Create(), PowerShellToolTests.InvokeBash(Child));

    [PwshFact]
    public Task Pwsh_CancellationKillsTree() =>
        AssertCanceledAsync(new PowerShellTool(_root, null, PwshFactAttribute.Pwsh).Create(), PowerShellToolTests.InvokeBash(Child));

    private async Task AssertTimeoutAsync(ToolFunction shell, string command)
    {
        var args = new AIFunctionArguments { ["command"] = command, ["timeout"] = JsonElement.Parse("9223372036854775807") };
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.StartsWith("error: timed out after 2s\npartial", await InvokeAsync(shell, args, guard.Token));
        await BashToolTests.AssertGoneAsync(await BashToolTests.ReadPidAsync(_root, "pid"));
    }

    private async Task AssertCanceledAsync(ToolFunction shell, string command)
    {
        using var cancel = new CancellationTokenSource();
        var call = InvokeAsync(shell, new AIFunctionArguments { ["command"] = command }, cancel.Token);
        int pid;
        try
        {
            pid = await BashToolTests.ReadPidAsync(_root, "pid");
            Assert.True(BashToolTests.IsAlive(pid), $"child {pid} exited before cancellation");
        }
        finally
        {
            cancel.Cancel();
            Assert.Equal("error: canceled", await call);
        }
        await BashToolTests.AssertGoneAsync(pid);
    }
}
