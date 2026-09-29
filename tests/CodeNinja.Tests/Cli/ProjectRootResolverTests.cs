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

        public ProcessResult Run(string fileName, string arguments, string? workingDirectory = null)
        {
            return new ProcessResult(ExitCode, StandardOutput, StandardError);
        }
    }

    [Fact]
    public void ResolveProjectRoot_InsideGitRepo_ReturnsGitTopLevel()
    {
        string expectedDir = Directory.GetCurrentDirectory();
        var runner = new FakeProcessRunner
        {
            ExitCode = 0,
            StandardOutput = expectedDir + "\n"
        };

        var resolver = new ProjectRootResolver(runner);
        string root = resolver.ResolveProjectRoot();

        Assert.Equal(Path.GetFullPath(expectedDir), root);
    }

    [Fact]
    public void ResolveProjectRoot_OutsideGitRepo_ReturnsCurrentWorkingDirectory()
    {
        string fakeCwd = Directory.GetCurrentDirectory();
        var runner = new FakeProcessRunner
        {
            ExitCode = 128,
            StandardError = "fatal: not a git repository (or any of the parent directories): .git"
        };

        var resolver = new ProjectRootResolver(runner);
        string root = resolver.ResolveProjectRoot(fakeCwd);

        Assert.Equal(Path.GetFullPath(fakeCwd), root);
    }

    [Fact]
    public void ResolveProjectRoot_LiveGitRepo_ResolvesRealRoot()
    {
        var resolver = new ProjectRootResolver();
        string root = resolver.ResolveProjectRoot();

        Assert.True(Directory.Exists(root));
        Assert.True(Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git")));
    }
}
