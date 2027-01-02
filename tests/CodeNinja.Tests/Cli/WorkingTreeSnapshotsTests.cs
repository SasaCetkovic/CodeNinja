using CodeNinja.Cli;
using CodeNinja.Utilities;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Real git in temporary repositories for the <c>/diff</c> working tree snapshots (FR22).
/// </summary>
public sealed class WorkingTreeSnapshotsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-snapshots-").FullName;

    private string Sessions => Path.Combine(_root, "sessions");

    public void Dispose() => TestGit.DeleteTempTree(_root);

    private string NewRepository(string name = "repo", params string[] initOptions)
    {
        string path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        TestGit.Run(path, ["init", "-q", .. initOptions]);
        return path;
    }

    /// <summary>Whether a loose object with this id was written anywhere under the session folder.</summary>
    private bool SessionsHold(string id) =>
        Directory.Exists(Sessions) && Directory.EnumerateFiles(Sessions, id[2..], SearchOption.AllDirectories)
            .Any(path => Path.GetFileName(Path.GetDirectoryName(path)) == id[..2]);

    private static void Write(string repo, string relative, string text)
    {
        string path = Path.Combine(repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private async Task<string> CaptureAsync(string repo)
    {
        var result = await WorkingTreeSnapshots.CaptureAsync(repo, Sessions);
        Assert.True(result.Status == SnapshotStatus.Ok, result.Text);
        return result.Text;
    }

    private async Task<string> DiffAsync(string repo, string baseline)
    {
        var result = await WorkingTreeSnapshots.DiffAsync(repo, Sessions, baseline);
        Assert.True(result.Status == SnapshotStatus.Ok, result.Text);
        return result.Text;
    }

    [Fact]
    public async Task RepositoryPathWithSeparatorsAndQuotesStillReachesItsObjects()
    {
        // Committed content is only in the repository's object directory, which reaches git as a quoted alternate:
        // unquoted, the ':' (';' on Windows) would split the path and git would copy the committed objects.
        string repo = NewRepository(OperatingSystem.IsWindows() ? "re;po q" : "re:po \"q\" \\x");
        Write(repo, "a.txt", "a\n");
        TestGit.Commit(repo);
        string headTree = TestGit.Run(repo, "rev-parse", "HEAD^{tree}").Trim();
        string blob = TestGit.Run(repo, "rev-parse", "HEAD:a.txt").Trim();
        string baseline = await CaptureAsync(repo);
        Assert.Equal(headTree, baseline);
        Assert.False(SessionsHold(headTree));
        Assert.False(SessionsHold(blob));

        Write(repo, "a.txt", "b\n");
        Assert.Contains("+b", WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline)));
        // New content is copied, so the checks above can see a written object.
        Assert.True(SessionsHold(TestGit.Run(repo, "hash-object", "a.txt").Trim()));
    }

    [Fact]
    public async Task ChangedFilesListsAddedModifiedAndDeletedFilesWithTheirStatusLetters()
    {
        string repo = NewRepository();
        Write(repo, "keep.txt", "k\n");
        Write(repo, "edit.txt", "one\n");
        Write(repo, "gone.txt", "g\n");
        Write(repo, Path.Combine("src", "old.cs"), "class A {}\n");
        TestGit.Commit(repo);
        string baseline = await CaptureAsync(repo);
        Assert.Equal(SnapshotResult.Ok(""), await WorkingTreeSnapshots.ChangedFilesAsync(repo, Sessions, baseline));

        Write(repo, "edit.txt", "two\n");
        File.Delete(Path.Combine(repo, "gone.txt"));
        Write(repo, Path.Combine("src", "new.cs"), "class B {}\n");
        // A move is a delete and an add (--no-renames).
        File.Move(Path.Combine(repo, "src", "old.cs"), Path.Combine(repo, "src", "moved.cs"));

        var result = await WorkingTreeSnapshots.ChangedFilesAsync(repo, Sessions, baseline);

        Assert.Equal(SnapshotStatus.Ok, result.Status);
        Assert.Equal(["M edit.txt", "D gone.txt", "A src/moved.cs", "A src/new.cs", "D src/old.cs"], result.Text.Split('\n'));
    }

    [Session.PlatformFact(Session.Needs.Unprivileged)]
    public async Task UnreadableFileIsLeftOutOfTheSnapshotAndDiffStillWorks()
    {
        string repo = NewRepository();
        Write(repo, "a.txt", "a\n");
        Write(repo, "locked.txt", "secret\n");
        string baseline;
        using (new UnreadableFixturePath(Path.Combine(repo, "locked.txt")))
        {
            baseline = await CaptureAsync(repo);

            Write(repo, "a.txt", "b\n");
            var lines = WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline));
            Assert.Equal(["diff --git a/a.txt b/a.txt"], lines.Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)));
            Assert.Contains("+b", lines);
        }

        // Readable again, the file shows as added: the baseline left it out.
        var changed = await WorkingTreeSnapshots.ChangedFilesAsync(repo, Sessions, baseline);
        Assert.Equal(SnapshotResult.Ok("M a.txt\nA locked.txt"), changed);
    }

    [Theory]
    [InlineData("check-ignore", "project.txt")]
    [InlineData("check-attr", "project.txt: project: set")]
    public async Task PassiveViewsUseWorkspaceRulesNotImplicitUserDefaults(string command, string expected)
    {
        var repo = NewRepository();
        Write(repo, ".gitignore", "project.txt\n");
        Write(repo, ".gitattributes", "project.txt project\n");
        var xdg = Path.Combine(_root, "xdg");
        Write(xdg, "git/ignore", "user.txt\n");
        Write(xdg, "git/attributes", "user.txt user\n");
        string[] args = command == "check-ignore" ? [command, "--no-index", "user.txt", "project.txt"]
            : [command, "-a", "--", "user.txt", "project.txt"];
        using var view = new PassiveGit();
        var start = PassiveGit.Start(repo);
        start.Environment["XDG_CONFIG_HOME"] = xdg;
        foreach (var (key, value) in view.Prepare(repo, Path.Combine(repo, ".git", "index"), Path.Combine(repo, ".git", "objects"), "sha1"))
            start.Environment[key] = value;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var result = await CodeNinja.Config.ProcessRunner.RunAsync(start);
        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.StandardError);
        Assert.Equal(expected, result.StandardOutput.Trim());
    }

    [Fact]
    public async Task PaneStatusCountsPorcelainEntriesAndIndividualUntrackedFilesWithoutTouchingGitMetadata()
    {
        var repo = NewRepository("repo", "-b", "topic/one");
        Write(repo, ".gitignore", "*.ignored\n");
        Write(repo, "both", "before\n");
        Write(repo, "unstaged", "before\n");
        Write(repo, "old name", "rename me\n");
        TestGit.Commit(repo);
        Assert.Equal(new GitSummary("topic/one", 0), await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None));
        Assert.Equal(new GitSummary("topic/one", 0, 0, 0), await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None, includeLines: true));

        Write(repo, "both", "staged\n");
        Write(repo, "added", "new\n");
        TestGit.Run(repo, "add", "both", "added");
        TestGit.Run(repo, "mv", "old name", "new name");
        Write(repo, "both", "modified again\nand extended\n");
        File.Delete(Path.Combine(repo, "unstaged"));
        Write(repo, "new/one", "one\n");
        Write(repo, OperatingSystem.IsWindows() ? "new/two" : "new/two\nlines", "two\n");
        Write(repo, "new/file.ignored", "ignored\n");
        var before = TestGit.Fingerprint(repo);

        Assert.Equal(new GitSummary("topic/one", 6), await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None));
        // Count the final contents of "both" once, the staged addition and the unstaged deletion, not the rename or untracked files.
        Assert.Equal(new GitSummary("topic/one", 6, 3, 2), await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None, includeLines: true));
        Assert.Equal(before, TestGit.Fingerprint(repo));
    }

    [Fact]
    public async Task PaneStatusInALinkedWorktreeUsesItsOwnBranchAndIndexAndCommonExcludes()
    {
        var repo = NewRepository();
        Write(repo, "tracked", "before\n");
        TestGit.Commit(repo);
        var linked = Path.Combine(_root, "linked");
        TestGit.Run(repo, "worktree", "add", "-q", "-b", "topic/linked", linked);
        Write(repo, ".git/info/exclude", "ignored\n");
        Write(linked, "ignored", "ignored\n");
        Write(linked, "tracked", "staged\n");
        TestGit.Run(linked, "add", "tracked");
        Assert.Equal(new GitSummary("topic/linked", 1), await WorkingTreeSnapshots.PaneStatusAsync(linked, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotsAndChildStatusHonorCommonExcludesButCleanupStillSeesThoseFiles(bool linked)
    {
        var repo = NewRepository();
        Write(repo, "tracked", "before\n");
        TestGit.Commit(repo);
        var root = linked ? Path.Combine(_root, "linked") : repo;
        if (linked) TestGit.Run(repo, "worktree", "add", "-q", "-b", "topic/linked", root);
        Write(repo, ".git/info/exclude", "scratch.log\n");
        Write(root, "scratch.log", "ignored before\n");
        var baseline = await CaptureAsync(root);
        Assert.Equal(TestGit.Run(root, "rev-parse", "HEAD^{tree}").Trim(), baseline);

        Write(root, "scratch.log", "ignored after\n");
        Write(root, "visible.txt", "visible\n");
        var diff = await DiffAsync(root, baseline);
        Assert.Contains("+visible", diff);
        Assert.DoesNotContain("scratch.log", diff);
        Assert.False(SessionsHold(TestGit.Run(root, "hash-object", "scratch.log").Trim()));
        Assert.Equal(SnapshotResult.Ok("A visible.txt"), await WorkingTreeSnapshots.ChangedFilesAsync(root, Sessions, baseline));
        var options = new CodeNinja.Config.ProcessRunOptions();
        var child = await WorkingTreeSnapshots.StatusAsync(root, false, options, CancellationToken.None);
        Assert.Equal(0, child.ExitCode);
        Assert.Contains("?? visible.txt", child.StandardOutput);
        Assert.DoesNotContain("scratch.log", child.StandardOutput);
        Assert.Equal(1, (await WorkingTreeSnapshots.PaneStatusAsync(root, CancellationToken.None))?.Changes);
        var cleanup = await WorkingTreeSnapshots.StatusAsync(root, true, options, CancellationToken.None);
        Assert.Contains("?? scratch.log", cleanup.StandardOutput);
    }

    [Fact]
    public async Task PaneStatusIncludesUnbornAndDetachedHeads_ButCleanupStillRequiresACommit()
    {
        var repo = NewRepository("repo", "-b", "new");
        Write(repo, "added", "new\n");
        TestGit.Run(repo, "add", "added");
        Assert.Equal(new GitSummary("new", 1), await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None));
        Assert.Equal(new GitSummary("new", 1), await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None, includeLines: true));
        await Assert.ThrowsAsync<IOException>(() => WorkingTreeSnapshots.StatusAsync(repo, true, new CodeNinja.Config.ProcessRunOptions(), CancellationToken.None));

        TestGit.Commit(repo);
        var id = TestGit.Run(repo, "rev-parse", "HEAD")[..7];
        TestGit.Run(repo, "checkout", "-q", "--detach");
        Write(repo, "added", "changed\n");
        Assert.Equal(new GitSummary("detached@" + id, 1), await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PaneStatusNeverDiscoversAParentRepositoryThroughAnInvalidProjectMarker(bool directory)
    {
        var repo = NewRepository("repo", "-b", "parent");
        var child = Directory.CreateDirectory(Path.Combine(repo, "nested")).FullName;
        if (directory) Directory.CreateDirectory(Path.Combine(child, ".git"));
        else Write(child, ".git", "gitdir: missing\n");
        Assert.Null(await WorkingTreeSnapshots.PaneStatusAsync(child, CancellationToken.None));
    }

    [Fact]
    public async Task PaneIndexCopyIsBoundedAndCancellable()
    {
        using var view = new PassiveGit();
        var index = Path.Combine(_root, "index");
        using (var stream = File.Create(index)) stream.SetLength(16 * 1024 * 1024 + 1);
        await Assert.ThrowsAsync<IOException>(() => view.CopyPaneIndexAsync(index, CancellationToken.None));

        File.WriteAllText(index, "index");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => view.CopyPaneIndexAsync(index, stop.Token));
    }

    [Fact]
    public async Task PaneStatusIsAbsentForPlainDirectoriesAndFailedInspections()
    {
        Assert.Null(await WorkingTreeSnapshots.PaneStatusAsync(_root, CancellationToken.None));
        Assert.Null(await WorkingTreeSnapshots.PaneStatusAsync(_root, CancellationToken.None, includeLines: true));
        var repo = NewRepository();
        Write(repo, ".git/index", "not an index");
        Assert.Null(await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None));
    }

    [Fact]
    public async Task PassiveSnapshotsAndChildStatusNeverRunLocalFiltersOrFsmonitor()
    {
        var repo = NewRepository();
        Write(repo, ".gitattributes", "*.txt filter=check diff=check\n");
        Write(repo, "a.txt", "before\n");
        File.WriteAllBytes(Path.Combine(repo, "data.bin"), [0, 1]);
        TestGit.Commit(repo);
        var marker = Path.Combine(_root, "ran");
        var touch = $"touch {ShellQuote.Quote(marker)}";
        TestGit.Run(repo, "config", "filter.check.clean", $"{touch}; cat");
        TestGit.Run(repo, "config", "filter.check.required", "true");
        TestGit.Run(repo, "config", "core.fsmonitor", touch);
        Write(repo, "a.txt", "changed\n");
        var baseline = await CaptureAsync(repo);
        TestGit.Run(repo, "config", "filter.check.process", $"{touch}; exit 1");
        Write(repo, "a.txt", "new text\n");
        Assert.Contains("+new text", await DiffAsync(repo, baseline));
        Assert.Equal(SnapshotResult.Ok("M a.txt"), await WorkingTreeSnapshots.ChangedFilesAsync(repo, Sessions, baseline));
        var status = await WorkingTreeSnapshots.StatusAsync(repo, false, new CodeNinja.Config.ProcessRunOptions(), CancellationToken.None);
        Assert.Equal(0, status.ExitCode);
        Assert.Contains(" M a.txt", status.StandardOutput);
        Assert.Equal(1, (await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None))?.Changes);
        TestGit.Run(repo, "config", "diff.external", touch);
        TestGit.Run(repo, "config", "diff.check.textconv", $"{touch}; cat");
        File.WriteAllBytes(Path.Combine(repo, "data.bin"), [0, 2, 3]);
        Assert.True(await WorkingTreeSnapshots.PaneStatusAsync(repo, CancellationToken.None, includeLines: true) is { Changes: 2, Added: 1, Deleted: 1 });
        Assert.False(File.Exists(marker));

        TestGit.Run(repo, "config", "--unset", "filter.check.process");
        TestGit.Run(repo, "config", "--unset", "core.fsmonitor");
        TestGit.Run(repo, "add", "a.txt");
        Assert.True(File.Exists(marker)); // Positive control: normal git add executes the filter.
    }

    [Fact]
    public async Task RepositoryHooksDoNotRun()
    {
        string repo = NewRepository();
        string marker = Path.Combine(_root, "hook-ran");
        string hook = Path.Combine(repo, ".git", "hooks", "post-index-change");
        // Git for Windows runs extensionless hooks through the interpreter named in the shebang.
        File.WriteAllText(hook, $"#!/bin/sh\ntouch {ShellQuote.Quote(marker)}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Write(repo, "a.txt", "a\n");

        string baseline = await CaptureAsync(repo);
        Write(repo, "a.txt", "b\n");
        await DiffAsync(repo, baseline);
        Assert.False(File.Exists(marker));

        // The hook itself works: a plain git add runs it.
        TestGit.Run(repo, "add", "-A");
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task SubmoduleShowsAsSubprojectCommitLinesAndNoDiffRunsInsideIt()
    {
        string source = NewRepository("subsrc");
        Write(source, ".gitattributes", "*.txt diff=tc\n");
        Write(source, "s.txt", "one\n");
        TestGit.Commit(source);
        string repo = NewRepository();
        Write(repo, "a.txt", "a\n");
        TestGit.Run(repo, "-c", "protocol.file.allow=always", "submodule", "add", "-q", source, "sub");
        TestGit.Commit(repo);
        Assert.True(Directory.Exists(Path.Combine(repo, ".git", "modules", "sub")));
        // diff.submodule=diff would run a git diff inside the submodule, which would run the submodule's caching textconv
        // driver (the cache commits its notes, so it needs an identity) and write under .git/modules.
        TestGit.Run(repo, "config", "diff.submodule", "diff");
        string sub = Path.Combine(repo, "sub");
        TestGit.Run(sub, "config", "user.name", "Test");
        TestGit.Run(sub, "config", "user.email", "test@example.com");
        TestGit.Run(sub, "config", "diff.tc.textconv", "sed s/^/tc:/");
        TestGit.Run(sub, "config", "diff.tc.cachetextconv", "true");

        string baseline = await CaptureAsync(repo);
        Write(sub, "s.txt", "ONE\n");
        TestGit.Commit(sub);
        var before = TestGit.Fingerprint(repo);
        var lines = WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline));

        Assert.Contains(lines, line => line.StartsWith("-Subproject commit ", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith("+Subproject commit ", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("tc:", StringComparison.Ordinal));
        Assert.Equal(before, TestGit.Fingerprint(repo));
    }
}
