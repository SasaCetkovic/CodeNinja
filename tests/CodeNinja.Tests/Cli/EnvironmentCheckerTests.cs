using CodeNinja.Cli;
using Xunit;

namespace CodeNinja.Tests.Cli;

public class EnvironmentCheckerTests
{
    private class FakeProcessRunner : IProcessRunner
    {
        public Dictionary<string, ProcessResult> Responses { get; } = new();

        public Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory,
            CancellationToken cancellationToken)
        {
            string key = $"{fileName} {arguments}".Trim();
            if (Responses.TryGetValue(key, out var res))
            {
                return Task.FromResult(res);
            }

            return Task.FromResult(new ProcessResult(-1, string.Empty, $"Command not found: {fileName}"));
        }
    }

    [Fact]
    public async Task CheckEnvironment_OnWindows_WithRipgrepMissing_ReturnsExitCode2WithWingetHint_AndNoRefusal()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0.windows.1", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.26", "");
        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => true,
            isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.StartsWith("Missing prerequisite: rg", result.ErrorMessage);
        Assert.Contains("winget install BurntSushi.ripgrep.MSVC", result.ErrorMessage);
        Assert.DoesNotContain("Linux and macOS only", result.ErrorMessage);
        Assert.DoesNotContain("WSL", result.ErrorMessage);
        Assert.DoesNotContain("apt", result.ErrorMessage);
    }

    [Fact]
    public async Task CheckEnvironment_OnWindows_WithEverythingPresent_Succeeds()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0.windows.1", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.26", "");
        runner.Responses["rg --version"] = new ProcessResult(0, "ripgrep 15.1.0", "");
        var checker = new EnvironmentChecker(processRunner: runner, isWindows: () => true, isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData("git", "Missing prerequisite: git", "winget install Git.Git")]
    [InlineData("bash", "Missing prerequisite: bash", "Git for Windows")]
    public async Task CheckEnvironment_OnWindows_WithGitOrBashMissing_GivesTheWingetHint(string missing, string message, string hint)
    {
        var runner = new FakeProcessRunner();
        foreach (var (tool, output) in new[] { ("git", "git version 2.45.0"), ("bash", "GNU bash, version 5.2.26"), ("rg", "ripgrep 15.1.0") })
        {
            if (tool != missing) runner.Responses[$"{tool} --version"] = new ProcessResult(0, output, "");
        }
        var checker = new EnvironmentChecker(processRunner: runner, isWindows: () => true, isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.StartsWith(message, result.ErrorMessage);
        Assert.Contains(hint, result.ErrorMessage);
        if (missing == "bash") Assert.Contains("PATH", result.ErrorMessage);
    }

    [Fact]
    public async Task CheckEnvironment_OnWindows_WithRipgrepOlderThan15_GivesTheWingetUpgradeHint()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.26", "");
        runner.Responses["rg --version"] = new ProcessResult(0, "ripgrep 14.1.0", "");
        var checker = new EnvironmentChecker(processRunner: runner, isWindows: () => true, isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("older than required 15", result.ErrorMessage);
        Assert.Contains("winget upgrade BurntSushi.ripgrep.MSVC", result.ErrorMessage);
    }

    [Fact]
    public async Task CheckEnvironment_WhenGitMissing_ReturnsExitCode2WithHint()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(127, "", "git: command not found");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(0, "ripgrep 15.1.0", "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("Missing prerequisite: git", result.ErrorMessage);
        Assert.Contains("sudo apt install git", result.ErrorMessage);
    }

    [Fact]
    public async Task CheckEnvironment_WhenGitMissingOnMac_ReturnsMacInstallHint()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(127, "", "git: command not found");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => true);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("brew install git", result.ErrorMessage);
    }

    [Fact]
    public async Task CheckEnvironment_WhenBashMissing_ReturnsExitCode2WithHint()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(127, "", "bash: command not found");
        runner.Responses["rg --version"] = new ProcessResult(0, "ripgrep 15.1.0", "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("Missing prerequisite: bash", result.ErrorMessage);
    }

    [Fact]
    public async Task CheckEnvironment_WhenRipgrepMissing_ReturnsExitCode2WithHint()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(127, "", "rg: command not found");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("Missing prerequisite: rg", result.ErrorMessage);
        Assert.Contains("sudo apt install ripgrep", result.ErrorMessage);
    }

    [Theory]
    [InlineData("ripgrep 14.1.0", 14)]
    [InlineData("ripgrep 13.0.0", 13)]
    [InlineData("ripgrep 0.10.0", 0)]
    public async Task CheckEnvironment_WhenRipgrepOlderThan15_ReturnsExitCode2WithUpgradeHint(string output, int _)
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(0, output, "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("older than required 15", result.ErrorMessage);
        Assert.Contains("upgrade ripgrep", result.ErrorMessage);
    }

    [Theory]
    [InlineData("ripgrep 15.0.0")]
    [InlineData("ripgrep 15.1.0")]
    [InlineData("ripgrep 16.0.0")]
    public async Task CheckEnvironment_WhenAllToolsPresentAndValid_ReturnsSuccess(string rgOutput)
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(0, rgOutput, "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ripgrep")]
    [InlineData("ripgrep version unknown")]
    [InlineData("garbage")]
    [InlineData("garbage 1.2")]
    [InlineData("ripgrep\n\nPCRE2 10.42")]
    [InlineData("ripgrep 99999999999.0.0")]
    public async Task CheckEnvironment_WhenRipgrepSucceedsWithUnparseableVersion_ReturnsExitCode2WithRawOutput(string rgOutput)
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(0, rgOutput, "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("rg version could not be parsed", result.ErrorMessage);
        Assert.Contains($"'{rgOutput.Trim()}'", result.ErrorMessage);
        Assert.Contains("sudo apt install ripgrep", result.ErrorMessage);
    }

    [Fact]
    public async Task CheckEnvironment_WhenRipgrepPrintsMultiLineRealFormat_UsesFirstVersionAndSucceeds()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(
            0,
            "ripgrep 15.1.0 (rev abc)\n\nfeatures:+pcre2\nPCRE2 10.42 is available",
            "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData("garbage 1.2")]
    [InlineData("ripgrep\n\nPCRE2 10.42")]
    public async Task CheckRipgrep_WhenVersionNotAtStartOfOutput_ReturnsExitCode2(string rgOutput)
    {
        var runner = new FakeProcessRunner();
        runner.Responses["rg --version"] = new ProcessResult(0, rgOutput, "");

        var checker = new EnvironmentChecker(processRunner: runner);
        var result = await checker.CheckRipgrepAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("rg version could not be parsed", result.ErrorMessage);
    }

    [Fact]
    public async Task CheckRipgrep_WhenValidVersionAtStart_ReturnsSuccess()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["rg --version"] = new ProcessResult(0, "ripgrep 15.1.0", "");

        var checker = new EnvironmentChecker(processRunner: runner);
        var result = await checker.CheckRipgrepAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.ErrorMessage);
    }
}
