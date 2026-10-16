using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>The project root (AD-17), resolved with real git in temporary directories.</summary>
public sealed class ProjectRootResolverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-project-root-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task InsideARepositorysSubdirectory_ResolvesToTheTopLevel_AndOutsideARepository_ToTheDirectory()
    {
        string repo = Path.Combine(_root, "repo");
        string nested = Path.Combine(repo, "src", "nested");
        Directory.CreateDirectory(nested);
        TestGit.Run(repo, "init", "-q");
        string plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        var resolver = new ProjectRootResolver(new DefaultProcessRunner());

        // git reports the top level with symbolic links resolved, so that is the expected path.
        string topLevel = Path.GetFullPath(TestGit.Run(repo, "rev-parse", "--show-toplevel").Trim());
        Assert.Equal(topLevel, await resolver.ResolveProjectRootAsync(nested, CancellationToken.None));
        Assert.Equal(Path.GetFullPath(plain), await resolver.ResolveProjectRootAsync(plain, CancellationToken.None));
    }
}
