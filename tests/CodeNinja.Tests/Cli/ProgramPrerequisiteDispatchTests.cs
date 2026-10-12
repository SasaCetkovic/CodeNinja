using CodeNinja.Cli;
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
        var originalOverride = Program.EnvironmentCheckerFactoryOverride;
        string? originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
        string? projectRoot = null;
        try
        {
            projectRoot = Directory.CreateTempSubdirectory("cn-prereq-project-").FullName;
            Directory.CreateDirectory(Path.Combine(projectRoot, ".codeninja"));
            File.WriteAllText(Path.Combine(projectRoot, ".codeninja", "settings.json"),
                """{"profiles":{"prereq-project-only":{"modelId":"prereq-project-model"}}}""");
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", projectRoot);
            Program.EnvironmentCheckerFactoryOverride = () => new EnvironmentChecker(
                processRunner: new AllMissingProcessRunner(),
                isWindows: () => false,
                isMacOS: () => false);
            return await ProgramHarness.RunAsync(args);
        }
        finally
        {
            Program.EnvironmentCheckerFactoryOverride = originalOverride;
            Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", originalProjectRoot);
            CommandLineTests.DeleteBestEffort(projectRoot);
        }
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task Help_WithAllToolsMissing_ExitsZeroAndPrintsUsage(string arg)
    {
        var result = await RunWithoutToolsAsync(new[] { arg });

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Usage", result.Stdout);
        Assert.DoesNotContain("Missing prerequisite", result.Stderr);
    }

    [Theory]
    [InlineData("profiles")]
    [InlineData("profiles list")]
    [InlineData("--list-profiles")]
    public async Task ProfileListing_WithAllToolsMissing_ExitsZeroAndListsProfiles(string commandLine)
    {
        var result = await RunWithoutToolsAsync(commandLine.Split(' '));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Available model profiles:", result.Stdout);
        Assert.Contains("GLM-5.3", result.Stdout);
        Assert.Contains("  - prereq-project-only:", result.Stdout.Split('\n').Select(line => line.TrimEnd('\r')));
        Assert.DoesNotContain("Missing prerequisite", result.Stderr);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-p x")]
    public async Task SessionCommand_WithGitMissing_ExitsTwoWithMissingPrerequisite(string commandLine)
    {
        var result = await RunWithoutToolsAsync(commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Missing prerequisite: git", result.Stderr);
    }
}
