using System.Diagnostics;
using CodeNinja.Search;

namespace CodeNinja.Tests.Search;

public sealed class RepositoryFilesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repo-files-").FullName;

    public RepositoryFilesTests()
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _root };
        start.ArgumentList.Add("init");
        start.ArgumentList.Add("-q");
        using var process = Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string P(string relative) => Path.Combine(_root, relative);

    private string Write(string relative, string content = "x\n")
    {
        var path = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void BuildArgumentsUsesPinnedIgnoreRespectingFlags()
    {
        Assert.Equal(["--no-config", "--sort=path", "--hidden", "--glob", "!.git/", "--no-ignore-global",
            "--files", "--null", "--", _root], RepositoryFiles.BuildArguments(_root));
        Assert.Equal(["--no-config", "--sort=path", "--hidden", "--glob", "!.git/", "--no-ignore-global",
            "--files", "--null", "--follow", "--", _root], RepositoryFiles.BuildArguments(_root, follow: true));
    }

    [Fact]
    public async Task ReturnsAbsoluteSortedPathsAndRespectsIgnoreRules()
    {
        Write(".gitignore", "ignored/\n*.log\n");
        var b = Write("b.py");
        var a = Write("a.py");
        var nested = Write("src/nested.cs");
        var hidden = Write(".hidden/file.txt");
        Write("ignored/skip.py");
        Write("debug.log");

        var files = await RepositoryFiles.DiscoverAsync(_root, null, CancellationToken.None);

        Assert.Equal(new[] { hidden, P(".gitignore"), a, b, nested }.Order(StringComparer.Ordinal), files);
        Assert.All(files, file => Assert.True(Path.IsPathFullyQualified(file)));
        Assert.DoesNotContain(files, file => file.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task ScopeLimitsResultsToTheRequestedDirectoryOrFile()
    {
        var inside = Write("src/inside.py");
        var file = Write("src/other.py");
        Write("outside.py");
        Assert.Equal([inside, file], await RepositoryFiles.DiscoverAsync(_root, "src", CancellationToken.None));
        Assert.Equal([file], await RepositoryFiles.DiscoverAsync(_root, file, CancellationToken.None));
    }

    [Fact]
    public async Task UnreadableDirectoryKeepsHealthyRecords()
    {
        if (OperatingSystem.IsWindows()) return;
        var healthy = Write("healthy.py");
        Write("locked/hidden.py");
        var locked = P("locked");
        UnixFileMode mode = File.GetUnixFileMode(locked);
        try
        {
            File.SetUnixFileMode(locked, UnixFileMode.None);
            var files = await RepositoryFiles.DiscoverAsync(_root, null, CancellationToken.None);
            Assert.Contains(healthy, files);
            Assert.DoesNotContain(files, file => file.StartsWith(locked + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        }
        finally { File.SetUnixFileMode(locked, mode); }
    }

    [Fact]
    public async Task MissingRootIsCleanSearchException()
    {
        var missing = P("missing");
        var error = await Assert.ThrowsAsync<SearchException>(() =>
            RepositoryFiles.DiscoverAsync(missing, null, CancellationToken.None));
        Assert.Contains(missing, error.Message);
        Assert.DoesNotContain("rg:", error.Message);
    }

    [Fact]
    public async Task UnreadableRootOrScopeIsCleanSearchException()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("locked/inner.py");
        var locked = P("locked");
        UnixFileMode mode = File.GetUnixFileMode(locked);
        try
        {
            File.SetUnixFileMode(locked, UnixFileMode.None);
            var rootError = await Assert.ThrowsAsync<SearchException>(() =>
                RepositoryFiles.DiscoverAsync(locked, null, CancellationToken.None));
            Assert.Contains(locked, rootError.Message);
            Assert.DoesNotContain("rg:", rootError.Message);

            var scopeError = await Assert.ThrowsAsync<SearchException>(() =>
                RepositoryFiles.DiscoverAsync(_root, locked, CancellationToken.None));
            Assert.Contains(locked, scopeError.Message);
            Assert.DoesNotContain("rg:", scopeError.Message);
            Assert.DoesNotContain('\n', scopeError.Message);
        }
        finally { File.SetUnixFileMode(locked, mode); }
    }

    [Fact]
    public async Task LinkScope_LeavesOutFilesBelowNestedLinks_AtAnyDepth()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("real/a.txt");
        Write("real/sub/b.txt");
        Write("real/sub/deep/c.txt");
        Write("real/sub/deep/d.txt");
        Write("real/z.txt");
        Write("other/linked.txt");
        Write("other/more/linked2.txt");
        Directory.CreateSymbolicLink(P("real/nested"), P("other"));
        Directory.CreateSymbolicLink(P("real/sub/deep/inner"), P("other"));
        File.CreateSymbolicLink(P("real/sub/file-link.txt"), P("other/linked.txt"));
        Directory.CreateSymbolicLink(P("alias"), P("real"));

        var files = await RepositoryFiles.DiscoverAsync(_root, "alias", CancellationToken.None);

        Assert.Equal(
            [P("alias/a.txt"), P("alias/sub/b.txt"), P("alias/sub/deep/c.txt"), P("alias/sub/deep/d.txt"), P("alias/z.txt")],
            files);
    }

    [Fact]
    public async Task CancellationPropagates()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RepositoryFiles.DiscoverAsync(_root, null, cancelled.Token));
    }
}
