using CodeNinja.Cli;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// DW-10: informational commands (help, profile listing) run without git, bash or rg; only session commands check them.
/// </summary>
[Collection("SequentialCli")]
public class ProgramPrerequisiteDispatchTests
{
    private sealed class AllMissingProcessRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory,
            CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(-1, string.Empty, $"Command not found: {fileName}"));
    }

    // Runs Main in a fresh temp project (DW-161: never this checkout's project tier) with git, bash and rg missing.
    private static async Task<ProgramHarness.Result> RunWithoutToolsAsync(string[] args)
    {
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        string? projectRoot = null;
        try
        {
            projectRoot = Directory.CreateTempSubdirectory("cn-prereq-project-").FullName;
            Directory.CreateDirectory(Path.Combine(projectRoot, ".codeninja"));
            File.WriteAllText(Path.Combine(projectRoot, ".codeninja", "settings.json"),
                """{"providers":{"prereq-project-only":{"endpoint":"http://127.0.0.1:9/v1"}},"profiles":[{"name":"prereq-project-only","type":"main","provider":"prereq-project-only","model":"prereq-project-model"}]}""");
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", projectRoot);
            return await ProgramHarness.RunAsync(args, configureServices: services =>
                services.AddTransient(_ => new EnvironmentChecker(new AllMissingProcessRunner())));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            CommandLineTests.DeleteBestEffort(projectRoot);
        }
    }

    // Help and the profile listing exit 0 without naming a prerequisite; a session and a one-shot run exit 2 naming git,
    // the first one checked.
    [Theory]
    [InlineData(0, "--help")]
    [InlineData(0, "profiles")]
    [InlineData(0, "--list-profiles")]
    [InlineData(2)]
    [InlineData(2, "-p", "x")]
    public async Task WithGitBashAndRgMissing_OnlySessionCommandsExit2NamingGit(int exitCode, params string[] args)
    {
        var result = await RunWithoutToolsAsync(args);

        Assert.True(result.ExitCode == exitCode, result.Stderr);
        if (exitCode == 0)
        {
            if (args[0] != "--help") Assert.Contains("  - prereq-project-only:", result.Stdout);
            Assert.NotEqual("", result.Stdout);
            Assert.DoesNotContain("prerequisite", result.Stderr);
        }
        else
        {
            Assert.Contains("git", result.Stderr);
        }
    }
}
