using System.Diagnostics;
using CodeNinja.Search;

namespace CodeNinja.Tests.Search;

/// <summary>
/// Repository file discovery: absolute, path-sorted files that honor ignore rules, healthy records kept past an
/// unreadable directory, and a link scope that does not follow nested links.
/// </summary>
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
}
