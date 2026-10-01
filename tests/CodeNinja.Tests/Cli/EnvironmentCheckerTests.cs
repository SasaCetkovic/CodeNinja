using CodeNinja.Cli;
using Xunit;

namespace CodeNinja.Tests.Cli;

public class EnvironmentCheckerTests
{
    private class FakeProcessRunner : IProcessRunner
    {
        public Dictionary<string, ProcessResult> Responses { get; } = new();

        public ProcessResult Run(string fileName, string arguments, string? workingDirectory = null)
        {
            string key = $"{fileName} {arguments}".Trim();
            if (Responses.TryGetValue(key, out var res))
            {
                return res;
            }

            return new ProcessResult(-1, string.Empty, $"Command not found: {fileName}");
        }
    }

    [Fact]
    public void CheckEnvironment_WhenOnWindows_ReturnsExitCode2AndSuggestsWsl()
    {
        var runner = new FakeProcessRunner();
        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => true,
            isMacOS: () => false);

        var result = checker.CheckEnvironment();

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("Linux and macOS only", result.ErrorMessage);
        Assert.Contains("WSL", result.ErrorMessage);
    }

    [Fact]
    public void CheckEnvironment_WhenGitMissing_ReturnsExitCode2WithHint()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(127, "", "git: command not found");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(0, "ripgrep 15.1.0", "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = checker.CheckEnvironment();

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("Missing prerequisite: git", result.ErrorMessage);
        Assert.Contains("sudo apt install git", result.ErrorMessage);
    }

    [Fact]
    public void CheckEnvironment_WhenGitMissingOnMac_ReturnsMacInstallHint()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(127, "", "git: command not found");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => true);

        var result = checker.CheckEnvironment();

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("brew install git", result.ErrorMessage);
    }

    [Fact]
    public void CheckEnvironment_WhenBashMissing_ReturnsExitCode2WithHint()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(127, "", "bash: command not found");
        runner.Responses["rg --version"] = new ProcessResult(0, "ripgrep 15.1.0", "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = checker.CheckEnvironment();

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("Missing prerequisite: bash", result.ErrorMessage);
    }

    [Fact]
    public void CheckEnvironment_WhenRipgrepMissing_ReturnsExitCode2WithHint()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(127, "", "rg: command not found");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = checker.CheckEnvironment();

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
    public void CheckEnvironment_WhenRipgrepOlderThan15_ReturnsExitCode2WithUpgradeHint(string output, int _)
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(0, output, "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = checker.CheckEnvironment();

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
    public void CheckEnvironment_WhenAllToolsPresentAndValid_ReturnsSuccess(string rgOutput)
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(0, rgOutput, "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = checker.CheckEnvironment();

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
    public void CheckEnvironment_WhenRipgrepSucceedsWithUnparseableVersion_ReturnsExitCode2WithRawOutput(string rgOutput)
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(0, rgOutput, "");

        var checker = new EnvironmentChecker(
            processRunner: runner,
            isWindows: () => false,
            isMacOS: () => false);

        var result = checker.CheckEnvironment();

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("rg version could not be parsed", result.ErrorMessage);
        Assert.Contains($"'{rgOutput.Trim()}'", result.ErrorMessage);
        Assert.Contains("sudo apt install ripgrep", result.ErrorMessage);
    }

    [Fact]
    public void CheckEnvironment_WhenRipgrepPrintsMultiLineRealFormat_UsesFirstVersionAndSucceeds()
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

        var result = checker.CheckEnvironment();

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData("garbage 1.2")]
    [InlineData("ripgrep\n\nPCRE2 10.42")]
    public void CheckRipgrep_WhenVersionNotAtStartOfOutput_ReturnsExitCode2(string rgOutput)
    {
        var runner = new FakeProcessRunner();
        runner.Responses["rg --version"] = new ProcessResult(0, rgOutput, "");

        var checker = new EnvironmentChecker(processRunner: runner);
        var result = checker.CheckRipgrep();

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.NotNull(result.ErrorMessage);
        Assert.Contains("rg version could not be parsed", result.ErrorMessage);
    }

    [Fact]
    public void CheckRipgrep_WhenValidVersionAtStart_ReturnsSuccess()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["rg --version"] = new ProcessResult(0, "ripgrep 15.1.0", "");

        var checker = new EnvironmentChecker(processRunner: runner);
        var result = checker.CheckRipgrep();

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.ErrorMessage);
    }
}
