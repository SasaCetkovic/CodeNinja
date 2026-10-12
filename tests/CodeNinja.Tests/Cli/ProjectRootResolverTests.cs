using CodeNinja.Cli;
using Xunit;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public class ProjectRootResolverTests
{
    private class FakeProcessRunner : IProcessRunner
    {
        public int ExitCode { get; set; } = 0;
        public string StandardOutput { get; set; } = "";
        public string StandardError { get; set; } = "";

        public Task<ProcessResult> RunAsync(string fileName, string arguments, string? workingDirectory,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new ProcessResult(ExitCode, StandardOutput, StandardError));
        }
    }

    [Fact]
    public async Task ResolveProjectRoot_InsideGitRepo_ReturnsGitTopLevel()
    {
        string expectedDir = Directory.GetCurrentDirectory();
        var runner = new FakeProcessRunner
        {
            ExitCode = 0,
            StandardOutput = expectedDir + "\n"
        };

        var resolver = new ProjectRootResolver(runner);
        string root = await resolver.ResolveProjectRootAsync(null, CancellationToken.None);

        Assert.Equal(Path.GetFullPath(expectedDir), root);
    }

    [Fact]
    public async Task ResolveProjectRoot_OutsideGitRepo_ReturnsCurrentWorkingDirectory()
    {
        string fakeCwd = Directory.GetCurrentDirectory();
        var runner = new FakeProcessRunner
        {
            ExitCode = 128,
            StandardError = "fatal: not a git repository (or any of the parent directories): .git"
        };

        var resolver = new ProjectRootResolver(runner);
        string root = await resolver.ResolveProjectRootAsync(fakeCwd, CancellationToken.None);

        Assert.Equal(Path.GetFullPath(fakeCwd), root);
    }

    [Fact]
    public async Task ResolveProjectRoot_LiveGitRepo_ResolvesRealRoot()
    {
        var resolver = new ProjectRootResolver();
        string root = await resolver.ResolveProjectRootAsync(null, CancellationToken.None);

        Assert.True(Directory.Exists(root));
        Assert.True(Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git")));
    }
}
