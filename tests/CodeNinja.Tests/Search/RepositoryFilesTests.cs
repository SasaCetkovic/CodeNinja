using System.Diagnostics;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Search;

namespace CodeNinja.Tests.Search;

/// <summary>
/// Repository file discovery: absolute, path-sorted files that honor ignore rules, healthy records kept past an
/// unreadable directory, and a link scope that does not follow nested links.
/// </summary>
public sealed class RepositoryFilesTests : IDisposable
{
    // Match ProjectRootResolver's physical Git root so rg anchors scope globs to that same path.
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-repo-files-").FullName);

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

    private string P(string relative) => Path.GetFullPath(relative, _root);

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
        var adjacent = Write("src.extra.cs");
        var hidden = Write(".hidden/file.txt");
        Write("ignored/skip.py");
        Write("debug.log");

        var files = await RepositoryFiles.DiscoverAsync(_root, null, CancellationToken.None);

        Assert.Equal(new[] { hidden, P(".gitignore"), a, b, nested, adjacent }.Order(StringComparer.Ordinal), files);
        Assert.All(files, file => Assert.True(Path.IsPathFullyQualified(file)));
        Assert.DoesNotContain(files, file => file.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task RespectIgnoreFalse_IncludesIgnoredAndHiddenFiles_AndStillExcludesGit()
    {
        Write(".gitignore", "ignored/\n*.log\n");
        Write(".ignore", "dotignored.txt\n");
        var kept = Write("a.py");
        var hidden = Write(".hidden/file.txt");
        var ignoredDirFile = Write("ignored/keep.py");
        var ignoredLog = Write("debug.log");
        var dotIgnored = Write("dotignored.txt");

        var files = await RepositoryFiles.DiscoverAsync(_root, null, CancellationToken.None, respectIgnore: false);

        Assert.Equal(
            new[] { hidden, P(".gitignore"), P(".ignore"), kept, ignoredLog, dotIgnored, ignoredDirFile }.Order(StringComparer.Ordinal),
            files);
        Assert.DoesNotContain(files, file => file.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar));

        // Explicit scope into an ignored directory also returns its files when respectIgnore is false.
        Assert.Equal([ignoredDirFile], await RepositoryFiles.DiscoverAsync(_root, P("ignored"), CancellationToken.None, respectIgnore: false));
        Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P(".git"), CancellationToken.None, respectIgnore: false));
        Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P(".git/config"), CancellationToken.None, respectIgnore: false));
    }

    [Fact]
    public async Task NoIgnore_LongScopeWalksOnlyTheDirectoryOrTheFilesImmediateParent()
    {
        // Long enough to exceed the synthetic scope-glob budget on an ancestor walk.
        var directory = new string('d', 130);
        var file = Write($"{directory}/keep.cs");
        var sibling = Write($"{directory}/sibling.cs");
        var child = Write($"{directory}/nested/other.cs");
        Write("unrelated.cs");

        var (files, listing) = await RepositoryFiles.DiscoverFilteredAsync(_root, file, false, "cs", CancellationToken.None);
        Assert.Equal([file], files);
        Assert.Equal([file, sibling], ListedFiles(listing));
        var (_, tree) = await RepositoryFiles.DiscoverFilteredAsync(_root, directory, false, "cs", CancellationToken.None);
        Assert.Equal([file, child, sibling], ListedFiles(tree));

        string[] ListedFiles(RipgrepResult result) => result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => Path.GetFullPath(name, P(directory))).ToArray();
    }

    [Session.PlatformFact(Session.Needs.Unix)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task UnreadableDirectoryKeepsHealthyRecords()
    {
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
    public void EmptyListing_RequiresActualTraversalErrorsToRecover()
    {
        var scope = P("src/sub");
        var failure = new RipgrepResult(2, "", " \n");
        var error = Assert.Throws<SearchException>(() => RepositoryFiles.ThrowOnListingFailure(failure, scope, _root));
        Assert.Contains("exit code 2", error.Message);

        const string denied = ": Permission denied (os error 13)";
        RepositoryFiles.ThrowOnListingFailure(failure with { StandardError = "rg: sibling" + denied }, scope, _root);
        foreach (var prefix in new[] { P("src"), "src", "rg: " + Path.Combine(".", "src") })
        {
            var listing = failure with { StandardError = prefix + denied, StandardOutput = "other.py\0" };
            Assert.Throws<SearchException>(() => RepositoryFiles.ThrowOnListingFailure(listing, scope, _root));
        }
    }

    [Fact]
    public async Task ScopedDiscovery_AnchorsExclusionsAndIgnoreRulesAboveTheProjectRoot()
    {
        Write(".gitignore", "project/src/ignored.cs\nproject/blocked/\n");
        var keep = Write("project/src/keep.cs");
        Write("project/src/ignored.cs");
        Write("project/blocked/file.cs");
        Write("project-other/src/other.cs");
        var root = P("project/");

        Assert.Equal([keep], await RepositoryFiles.DiscoverAsync(root, "src/", CancellationToken.None));
        Assert.Equal([keep], await RepositoryFiles.DiscoverAsync(root, keep, CancellationToken.None));
        Assert.Empty(await RepositoryFiles.DiscoverAsync(root, "blocked", CancellationToken.None));
        Assert.Equal([keep], await RepositoryFiles.DiscoverAsync(P("project-other"), P("project/src"), CancellationToken.None));
    }

    [Theory]
    [InlineData("[[...slug]]", "[[...slug]a")]
    [InlineData("foo]]bar", "fooa]bar")]
    [InlineData("dir]", "dirx")]
    [InlineData("dir-", "dirx")]
    [InlineData("dir^", "dirx")]
    [InlineData("dir!", "dirx")]
    public async Task ScopedGlobs_KeepTheLiteralNameAndPruneDivergingSiblings(string target, string sibling)
    {
        var keep = Write($"{target}/keep.py");
        Write($"{sibling}/other.py");

        // Check the walk itself: post-filtering would hide a failure to prune.
        var argv = RepositoryFiles.BuildArguments(_root, P(target));
        var listing = await RipgrepRunner.RunAsync(argv, _root, CancellationToken.None);
        Assert.Equal(0, listing.ExitCode);
        var file = Assert.Single(listing.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(keep, P(file));
    }

    [SymlinkFact]
    public async Task LinkScope_LeavesOutFilesBelowNestedLinks_AtAnyDepth()
    {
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
        Assert.Equal(files, await RepositoryFiles.DiscoverAsync(_root, "alias/", CancellationToken.None));
        Assert.Equal(files, await RepositoryFiles.DiscoverAsync(P("alias/"), null, CancellationToken.None));
    }

    [Fact]
    public async Task NarrowDirectoryScope_DoesNotWalkUnrelatedTrees_AndRespectsAncestorIgnores()
    {
        Write(".gitignore", "*.tmp\nignored_dir/\nblocked/*\n!blocked/allowed.py\nignored_file.py\n");
        Write(".ignore", "*.ign\nign_by_dotignore/\n");
        Write(".rgignore", "*.rgign\nign_by_rgignore/\n");

        var keep = Write("src/mod/keep.py");
        Write("src/mod/skip.tmp");
        Write("src/mod/skip.ign");
        Write("src/mod/skip.rgign");
        Write("ignored_dir/a.py");
        Write("ignored_dir/sub/b.py");
        Write("ign_by_dotignore/a.py");
        Write("ign_by_rgignore/a.py");
        var blockedAllowed = Write("blocked/allowed.py");
        Write("blocked/no.py");
        Write("ignored_file.py");
        Write("s/other.py");
        Write("src2/other.py");
        Write("src/locked_sibling/secret.py");
        Write("unrelated_locked/secret.py");

        // Special glob metacharacters and non-ASCII characters in scoped directory names.
        var special = Write("目录/a[1]{x,y}-!^/ok.py");
        Write("目录/a[1]{x,y}-!^/skip.tmp");
        Write("目录/a[2]/other.py");

        if (!OperatingSystem.IsWindows())
        {
            string[] lockedDirs = [P("s"), P("src2"), P("src/locked_sibling"), P("unrelated_locked")];
            var modes = lockedDirs.ToDictionary(d => d, File.GetUnixFileMode);
            try
            {
                foreach (var dir in lockedDirs)
                {
                    File.SetUnixFileMode(dir, UnixFileMode.None);
                }

                // Direct proof against ripgrep: scoped arguments never open any locked sibling or unrelated tree
                // (exit 0 and empty stderr), whereas an unscoped root walk hits permission errors.
                var scopedArgv = RepositoryFiles.BuildArguments(_root, P("src/mod"));
                var scopedRun = await RipgrepRunner.RunAsync(scopedArgv, _root, CancellationToken.None);
                Assert.Equal(0, scopedRun.ExitCode);
                Assert.Equal(string.Empty, scopedRun.StandardError);

                var unscopedArgv = RepositoryFiles.BuildArguments(_root, _root);
                var unscopedRun = await RipgrepRunner.RunAsync(unscopedArgv, _root, CancellationToken.None);
                Assert.Equal(2, unscopedRun.ExitCode);
                Assert.Contains("Permission denied", unscopedRun.StandardError);

                Assert.Equal([keep], await RepositoryFiles.DiscoverAsync(_root, P("src/mod"), CancellationToken.None));
                Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P("ignored_dir"), CancellationToken.None));
                Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P("ignored_dir/sub"), CancellationToken.None));
                Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P("ign_by_dotignore"), CancellationToken.None));
                Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P("ign_by_rgignore"), CancellationToken.None));
                Assert.Equal([blockedAllowed], await RepositoryFiles.DiscoverAsync(_root, P("blocked"), CancellationToken.None));
                Assert.Equal([blockedAllowed], await RepositoryFiles.DiscoverAsync(_root, blockedAllowed, CancellationToken.None));
                Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P("blocked/no.py"), CancellationToken.None));
                Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P("ignored_file.py"), CancellationToken.None));
                Assert.Equal([special], await RepositoryFiles.DiscoverAsync(_root, P("目录/a[1]{x,y}-!^"), CancellationToken.None));
            }
            finally
            {
                foreach (var (dir, mode) in modes)
                {
                    File.SetUnixFileMode(dir, mode);
                }
            }
        }
        else
        {
            Assert.Equal([keep], await RepositoryFiles.DiscoverAsync(_root, P("src/mod"), CancellationToken.None));
            Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P("ignored_dir"), CancellationToken.None));
            Assert.Equal([blockedAllowed], await RepositoryFiles.DiscoverAsync(_root, P("blocked"), CancellationToken.None));
            Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P("ignored_file.py"), CancellationToken.None));
        }
    }

    [Fact]
    public async Task ScopedDiscovery_PreservesNestedRepos_OutOfRootScopes_AndScopeTraversalErrors()
    {
        Write(".gitignore", "ignored_nested/\n*.rootignored\n");

        // Nested git repository (unignored): its own .gitignore applies and resets parent .gitignore.
        var nested = Directory.CreateDirectory(P("nested")).FullName;
        using (var git = Process.Start(new ProcessStartInfo("git") { WorkingDirectory = nested, ArgumentList = { "init", "-q" } })!)
        {
            git.WaitForExit();
            Assert.Equal(0, git.ExitCode);
        }
        Write("nested/.gitignore", "*.nested\n");
        var nestedOk = Write("nested/sub/ok.py");
        var nestedRootExt = Write("nested/sub/kept.rootignored");
        Write("nested/sub/skip.nested");
        Write("nested/other/elsewhere.py");

        // Nested git repository ignored by parent .gitignore: stays excluded.
        var ignoredNested = Directory.CreateDirectory(P("ignored_nested")).FullName;
        using (var git = Process.Start(new ProcessStartInfo("git") { WorkingDirectory = ignoredNested, ArgumentList = { "init", "-q" } })!)
        {
            git.WaitForExit();
            Assert.Equal(0, git.ExitCode);
        }
        Write("ignored_nested/sub/hidden.py");

        Assert.Equal([nestedRootExt, nestedOk], await RepositoryFiles.DiscoverAsync(_root, P("nested/sub"), CancellationToken.None));
        Assert.Empty(await RepositoryFiles.DiscoverAsync(_root, P("ignored_nested/sub"), CancellationToken.None));

        // Supported out-of-root scope with its own enclosing repository and ignore file.
        var externalRoot = Directory.CreateTempSubdirectory("cn-repo-ext-").FullName;
        try
        {
            using (var git = Process.Start(new ProcessStartInfo("git") { WorkingDirectory = externalRoot, ArgumentList = { "init", "-q" } })!)
            {
                git.WaitForExit();
                Assert.Equal(0, git.ExitCode);
            }
            File.WriteAllText(Path.Combine(externalRoot, ".gitignore"), "*.skip\n");
            Directory.CreateDirectory(Path.Combine(externalRoot, "pkg"));
            var extKeep = Path.Combine(externalRoot, "pkg", "keep.cs");
            File.WriteAllText(extKeep, "class K {}\n");
            File.WriteAllText(Path.Combine(externalRoot, "pkg", "drop.skip"), "x\n");
            Directory.CreateDirectory(Path.Combine(externalRoot, "other"));
            File.WriteAllText(Path.Combine(externalRoot, "other", "other.cs"), "class O {}\n");

            Assert.Equal([extKeep], await RepositoryFiles.DiscoverAsync(_root, Path.Combine(externalRoot, "pkg"), CancellationToken.None));
        }
        finally
        {
            Directory.Delete(externalRoot, recursive: true);
        }

        // Unreadable target scope itself throws SearchException; unreadable child inside scope keeps healthy siblings.
        if (!OperatingSystem.IsWindows())
        {
            var okInside = Write("scoped/ok.py");
            Write("scoped/locked_child/bad.py");
            var lockedChild = P("scoped/locked_child");
            var mode = File.GetUnixFileMode(lockedChild);
            try
            {
                File.SetUnixFileMode(lockedChild, UnixFileMode.None);
                Assert.Equal([okInside], await RepositoryFiles.DiscoverAsync(_root, P("scoped"), CancellationToken.None));
                await Assert.ThrowsAsync<SearchException>(() => RepositoryFiles.DiscoverAsync(_root, lockedChild, CancellationToken.None));
            }
            finally
            {
                File.SetUnixFileMode(lockedChild, mode);
            }
        }
    }
}
