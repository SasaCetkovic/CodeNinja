using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

public class EnvironmentCheckerTests
{
    private class FakeProcessRunner : IProcessRunner
    {
        public Dictionary<string, ProcessResult> Responses { get; } = new();

        public List<string> Calls { get; } = [];

        public Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory,
            CancellationToken cancellationToken)
        {
            string key = $"{fileName} {arguments}".Trim();
            Calls.Add(key);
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
        runner.Responses["/opt/bin/git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["/opt/bin/bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        runner.Responses["/opt/bin/rg --version"] = new ProcessResult(0, rgOutput, "");
        var checker = new EnvironmentChecker(processRunner: runner, findExecutable: FoundInOptBin);

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(exitCode == 0, result.Success);
        Assert.Equal(exitCode == 0, result.ErrorMessage is null);
    }

    /// <summary>Every program found in <c>/opt/bin</c>: the probes run that path.</summary>
    private static string? FoundInOptBin(string name) => "/opt/bin/" + name;

    // DW-249: a program not in a folder of PATH is missing without a probe; on Windows the bash hint names Git for
    // Windows and says WSL's bash is not used.
    [Fact]
    public async Task ABashThatIsNotFound_IsMissingWithoutAProbe_WithTheGitForWindowsHintOnWindows()
    {
        var runner = new FakeProcessRunner();
        runner.Responses["/opt/bin/git --version"] = new ProcessResult(0, "git version 2.45.0", "");
        runner.Responses["bash --version"] = new ProcessResult(0, "GNU bash, version 5.2.0", "");
        var checker = new EnvironmentChecker(runner, isWindows: () => true,
            findExecutable: name => name == "bash" ? null : FoundInOptBin(name));

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("Missing prerequisite: bash.\nInstall hint: winget install Git.Git. CodeNinja runs the bin\\bash.exe of the " +
                     "Git for Windows install whose git is on PATH (its cmd folder on PATH is enough), otherwise the first bash " +
                     "on PATH that is not WSL's",
            result.ErrorMessage);
        Assert.Equal(["/opt/bin/git --version"], runner.Calls);
    }

    // DW-249: git or rg not in a folder of PATH is missing, with its hint, and is never probed, even where a bare-name
    // probe would answer.
    [Theory]
    [InlineData("git", "Missing prerequisite: git.\nInstall hint: winget install Git.Git", "")]
    [InlineData("rg", "Missing prerequisite: rg (ripgrep >= 15 is required).\nInstall hint: winget install BurntSushi.ripgrep.MSVC",
        "/opt/bin/git --version,/opt/bin/bash --version")]
    public async Task AGitOrRgThatIsNotFound_IsMissingWithoutAProbe(string missing, string message, string probes)
    {
        var runner = new FakeProcessRunner();
        foreach (string name in new[] { "git", "bash", "rg" })
        {
            var answer = new ProcessResult(0, name == "rg" ? "ripgrep 15.1.0" : $"{name} version 9", "");
            runner.Responses[$"{name} --version"] = answer;
            runner.Responses[$"/opt/bin/{name} --version"] = answer;
        }

        var checker = new EnvironmentChecker(runner, isWindows: () => true,
            findExecutable: name => name == missing ? null : FoundInOptBin(name));

        var result = await checker.CheckEnvironmentAsync(CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(message, result.ErrorMessage);
        Assert.Equal(probes.Split(',', StringSplitOptions.RemoveEmptyEntries), runner.Calls);
    }
}
