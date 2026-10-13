using CodeNinja.Cli;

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

    [Theory]
    [InlineData("ripgrep 15.1.0 (rev abc)\n\nfeatures:+pcre2\nPCRE2 10.42 is available", 0)]
    [InlineData("ripgrep 15.0.0", 0)]
    [InlineData("ripgrep 16.0.0", 0)]
    [InlineData("ripgrep 14.1.0", 2)]
    [InlineData("ripgrep 0.10.0", 2)]
    [InlineData("", 2)]
    [InlineData("ripgrep version unknown", 2)]
    [InlineData("ripgrep 99999999999.0.0", 2)]
    [InlineData("garbage 1.2", 2)]
    [InlineData("ripgrep\n\nPCRE2 10.42", 2)]
    public async Task Ripgrep15OrLaterInItsFirstLinePasses_AnOlderUnparseableOrNonLeadingVersionExits2(string rgOutput,
        int exitCode)
    {
        var runner = new FakeProcessRunner();
        runner.Responses["git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["rg --version"] = new ProcessResult(0, rgOutput, "");
        var checker = new EnvironmentChecker(processRunner: runner);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(exitCode == 0, result.Success);
        Assert.Equal(exitCode == 0, result.ErrorMessage is null);
    }
}
