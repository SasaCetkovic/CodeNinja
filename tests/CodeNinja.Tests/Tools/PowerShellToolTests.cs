using System.Diagnostics;
using CodeNinja.Config;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

/// <summary>
/// <see cref="PowerShellTool"/>: the argv, environment and timeout run against a stand-in executable on every machine;
/// the <see cref="PwshFactAttribute"/> test runs the real <c>pwsh</c> and skips without it.
/// </summary>
public sealed class PowerShellToolTests : IDisposable
{
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-pwsh-").FullName);
    private readonly string _bin = Directory.CreateTempSubdirectory("cn-pwsh-bin-").FullName;

    public void Dispose()
    {
        foreach (string folder in new[] { _root, _bin })
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A bash script standing in for <c>pwsh</c>.</summary>
    private string FakePwsh(string body) =>
        TestScripts.WriteExecutable(Path.Combine(_bin, "pwsh"), "#!/bin/bash\n" + body + "\n");

    private async Task<string> Run(string command, object timeout, string executable)
    {
        var args = new AIFunctionArguments { ["command"] = command, ["timeout"] = timeout };
        return Assert.IsType<string>(await new PowerShellTool(_root, null, executable).Create().InvokeAsync(args, CancellationToken.None));
    }

    [Fact]
    public async Task Argv_IsNoProfileNonInteractiveCommand_InProjectRoot_WithNoColor_AndStdinClosed()
    {
        string pwd = OperatingSystem.IsWindows() ? "cygpath -aw ." : "pwd";
        string fake = FakePwsh($$"""
            printf '<%s>\n' "$@"
            echo "NO_COLOR=${NO_COLOR-unset}"
            {{pwd}}
            cat
            exit 4
            """);

        string result = await Run("Write-Output 'a b'; exit 3", timeout: 10000, executable: fake);

        Assert.Equal($"<-NoProfile>\n<-NonInteractive>\n<-Command>\n<Write-Output 'a b'; exit 3>\nNO_COLOR=1\n{_root}\nexit code: 4", result);
    }

    internal const string WaitChild = "Wait-TestChild";

    internal static string ChildHost(string root) => OperatingSystem.IsWindows()
        ? Path.Combine(AppContext.BaseDirectory, "CodeNinja.TestScriptHost.exe")
        : TestScripts.WriteExecutable(Path.Combine(root, "pwsh"), "#!/bin/bash\n" + ShellTimeoutTests.Child + "\n");

    [Fact]
    public async Task Timeout_KillsTree_SharesBashContract()
    {
        string fake = ChildHost(_bin);

        var watch = Stopwatch.StartNew();
        string result = await Run(WaitChild, timeout: 1000, executable: fake);
        watch.Stop();

        Assert.StartsWith("error: timed out after 1s\npartial", result);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        await BashToolTests.AssertGoneAsync(await BashToolTests.ReadPidAsync(_root, "pid"));
    }

    // A pwsh that cannot start is a tool error, not an exception. (One not found in a folder of PATH is the e2e
    // PathWithoutProgramsTests case.)
    [Fact]
    public async Task AMissingPwsh_IsAToolError_NamingTheRequirement()
    {
        string result = await Run("Write-Output hi", timeout: 10000, executable: Path.Combine(_bin, "pwsh"));

        Assert.StartsWith("error: cannot run pwsh: ", result);
        Assert.EndsWith(". PowerShell 7.6 or later must be on PATH", result);
    }

    // A plain `bash` in PowerShell can resolve to WSL rather than Git Bash.
    internal static string InvokeBash(string command)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        return $"& {Quote(ExecutablePaths.Require(ExecutablePaths.Bash))} -c {Quote(command)}";
    }

    [PwshFact]
    public async Task Pwsh_ExitCodeContract()
    {
        string pwsh = PwshFactAttribute.Pwsh!;

        // Output then the exit code, run in the project root; an explicit exit is the exit code.
        Assert.Equal($"hi{Environment.NewLine}{_root}{Environment.NewLine}exit code: 0", await Run("Write-Output hi; (Get-Location).Path", 10000, pwsh));
        Assert.Equal($"x{Environment.NewLine}exit code: 3", await Run("Write-Output x; exit 3", 10000, pwsh));

        // A failing native command makes the exit code 1 unless the command passes its code on.
        string native = InvokeBash("exit 5");
        Assert.Equal("exit code: 1", await Run(native, 10000, pwsh));
        Assert.Equal("exit code: 5", await Run(native + "; exit $LASTEXITCODE", 10000, pwsh));

        // A failing cmdlet last is exit code 1 with plain error text, not a tool error.
        string failed = await Run("Get-Item /nope", 10000, pwsh);
        Assert.DoesNotContain('\u001b', failed);
        Assert.EndsWith("\nexit code: 1", failed);
        Assert.False(failed.StartsWith("error:", StringComparison.Ordinal));
    }
}
