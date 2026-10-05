using System.Diagnostics;
using System.Security.Cryptography;
using CodeNinja.Cli;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Real git in temporary repositories for the <c>/diff</c> working tree snapshots (FR22).
/// </summary>
public sealed class WorkingTreeSnapshotsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-snapshots-").FullName;

    private string Sessions => Path.Combine(_root, "sessions");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string NewRepository(string name = "repo", params string[] initOptions)
    {
        string path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        TestGit.Run(path, ["init", "-q", .. initOptions]);
        return path;
    }

    private string[] TreePaths(string repo, string tree) =>
        TestGit.LsTree(repo, Sessions, tree).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static void Write(string repo, string relative, string text)
    {
        string path = Path.Combine(repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private async Task<string> CaptureAsync(string repo)
    {
        var result = await WorkingTreeSnapshots.CaptureAsync(repo, Sessions);
        Assert.Equal(SnapshotStatus.Ok, result.Status);
        Assert.True(WorkingTreeSnapshots.IsTreeId(result.Text), result.Text);
        return result.Text;
    }

    private async Task<string> DiffAsync(string repo, string baseline)
    {
        var result = await WorkingTreeSnapshots.DiffAsync(repo, Sessions, baseline);
        Assert.True(result.Status == SnapshotStatus.Ok, result.Text);
        return result.Text;
    }

    [Fact]
    public async Task OutsideAGitWorkTreeEveryOperationIsNotGitAndNothingIsWritten()
    {
        string plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        File.WriteAllText(Path.Combine(plain, "a.txt"), "a\n");

        Assert.Equal(SnapshotResult.NotGit, await WorkingTreeSnapshots.CheckAsync(plain));
        Assert.Equal(SnapshotResult.NotGit, await WorkingTreeSnapshots.CaptureAsync(plain, Sessions));
        Assert.Equal(SnapshotResult.NotGit, await WorkingTreeSnapshots.DiffAsync(plain, Sessions, new string('a', 40)));
        Assert.False(Directory.Exists(Sessions));
    }

    [Fact]
    public async Task FreshRepositoryWithoutCommitsOrIndexGetsABaselineAndNewFilesDiffAsAdded()
    {
        string repo = NewRepository();
        Write(repo, "a.txt", "a\n");
        Assert.False(File.Exists(Path.Combine(repo, ".git", "index")));

        Assert.Equal(SnapshotResult.Ok(""), await WorkingTreeSnapshots.CheckAsync(repo));
        string baseline = await CaptureAsync(repo);
        Assert.False(File.Exists(Path.Combine(repo, ".git", "index")));
        Assert.True(Directory.Exists(WorkingTreeSnapshots.ObjectStorePath(Sessions)));

        // The baseline tree holds the start-time working tree, untracked files included.
        Assert.Equal("a.txt", TestGit.LsTree(repo, Sessions, baseline).Trim());

        Write(repo, "new.txt", "n\n");
        string diff = await DiffAsync(repo, baseline);

        Assert.Equal(
            ["diff --git a/new.txt b/new.txt", "new file mode 100644", "--- /dev/null", "+++ b/new.txt", "@@ -0,0 +1 @@", "+n"],
            WorkingTreeSnapshots.DisplayLines(diff).Where(line => !line.StartsWith("index ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DiffShowsEditsNewAndDeletedFilesAndLeavesOutIgnoredOnes()
    {
        string repo = NewRepository();
        Write(repo, ".gitignore", "ign/\n");
        Write(repo, "a.txt", "one\ntwo\nthree\n");
        Write(repo, "old.txt", "old\n");
        TestGit.Commit(repo);
        Write(repo, "untracked.txt", "u\n");
        string baseline = await CaptureAsync(repo);

        Write(repo, "a.txt", "one\nTWO\nthree\n");
        File.Delete(Path.Combine(repo, "old.txt"));
        Write(repo, "ign/x", "ignored\n");
        Write(repo, "new.txt", "n\n");
        var lines = WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline));

        Assert.Equal(
            ["diff --git a/a.txt b/a.txt", "diff --git a/new.txt b/new.txt", "diff --git a/old.txt b/old.txt"],
            lines.Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)));
        Assert.Contains("-two", lines);
        Assert.Contains("+TWO", lines);
        Assert.Contains("deleted file mode 100644", lines);
        Assert.Contains("-old", lines);
        Assert.Contains("+n", lines);
        Assert.DoesNotContain(lines, line => line.Contains("ign/x", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("untracked.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnchangedWorkingTreeGivesAnEmptyDiff()
    {
        string repo = NewRepository();
        Write(repo, "a.txt", "a\n");
        TestGit.Commit(repo);
        Write(repo, "b.txt", "b\n");
        string baseline = await CaptureAsync(repo);

        Assert.Equal("", await DiffAsync(repo, baseline));
        Assert.Equal(baseline, await CaptureAsync(repo));
    }

    [Fact]
    public async Task SnapshotsAndDiffsNeverChangeTheRepositoryGitDirectory()
    {
        string repo = NewRepository();
        // A split index would otherwise get a new shared index file under .git when the snapshot writes its index.
        TestGit.Run(repo, "config", "core.splitIndex", "true");
        TestGit.Run(repo, "config", "splitIndex.maxPercentChange", "0");
        Write(repo, "a.txt", "a\n");
        Write(repo, "b.txt", "b\n");
        TestGit.Commit(repo);
        Write(repo, "a.txt", "changed\n");
        Write(repo, "staged.txt", "s\n");
        TestGit.Run(repo, "add", "staged.txt");
        Write(repo, "untracked.txt", "u\n");
        var before = TestGit.Fingerprint(repo);

        string baseline = await CaptureAsync(repo);
        Write(repo, "b.txt", "changed too\n");
        Write(repo, "later.txt", "l\n");
        await DiffAsync(repo, baseline);

        Assert.Equal(before, TestGit.Fingerprint(repo));
    }

    [Fact]
    public async Task LostObjectStoreFailsWithGitsFirstLine()
    {
        string repo = NewRepository();
        Write(repo, "a.txt", "a\n");
        string baseline = await CaptureAsync(repo);
        Directory.Delete(WorkingTreeSnapshots.ObjectStorePath(Sessions), recursive: true);
        // An unchanged tree would be written again under the same id, so something must change.
        Write(repo, "a.txt", "b\n");

        var result = await WorkingTreeSnapshots.DiffAsync(repo, Sessions, baseline);

        Assert.Equal(SnapshotStatus.Failed, result.Status);
        Assert.StartsWith("fatal: ", result.Text);
        Assert.Contains(baseline, result.Text);
        Assert.DoesNotContain('\n', result.Text);
    }

    [Fact]
    public async Task RepositoryPathWithSeparatorsAndQuotesStillReachesItsObjects()
    {
        // Committed content is only in the repository's object directory, which reaches git as a quoted alternate:
        // unquoted, the ':' would split the path, git would not find the committed objects and would copy them all.
        string repo = NewRepository("re:po \"q\" \\x");
        Write(repo, "a.txt", "a\n");
        TestGit.Commit(repo);
        string headTree = TestGit.Run(repo, "rev-parse", "HEAD^{tree}").Trim();
        string blob = TestGit.Run(repo, "rev-parse", "HEAD:a.txt").Trim();
        string baseline = await CaptureAsync(repo);
        Assert.Equal(headTree, baseline);
        Assert.False(TestGit.StoreHas(Sessions, headTree));
        Assert.False(TestGit.StoreHas(Sessions, blob));

        Write(repo, "a.txt", "b\n");
        Assert.Contains("+b", WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline)));
    }

    [Fact]
    public async Task ControlCharactersBecomeUnderscoresAndCarriageReturnsAreDropped()
    {
        string repo = NewRepository();
        Write(repo, "a.txt", "plain\r\n");
        string baseline = await CaptureAsync(repo);
        Write(repo, "a.txt", "plain\r\nesc\u001b[31m rlo\u202e x\r\n");

        var lines = WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline));

        Assert.Contains(" plain", lines);
        Assert.Contains("+esc_[31m rlo_ x", lines);
        Assert.DoesNotContain(lines, line => line.EndsWith('_') || line.Contains('\r') || line.Contains('\u001b'));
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

    [Fact]
    public async Task ChangedFilesQuotesAnOddPath_AndKeepsOtherNamesAsTheyAre()
    {
        string repo = NewRepository();
        string odd = "tab\there \"q\".txt";
        string spaced = "with space ü.txt";
        string baseline = await CaptureAsync(repo);
        Write(repo, odd, "x\n");
        Write(repo, spaced, "y\n");

        var result = await WorkingTreeSnapshots.ChangedFilesAsync(repo, Sessions, baseline);

        Assert.Equal(SnapshotStatus.Ok, result.Status);
        Assert.Equal(["A \"tab\\there \\\"q\\\".txt\"", "A with space ü.txt"], result.Text.Split('\n'));
    }

    [Fact]
    public async Task ChangedFilesOutsideAGitWorkTreeIsNotGit_AndAMissingBaselineFails()
    {
        string plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        Assert.Equal(SnapshotResult.NotGit, await WorkingTreeSnapshots.ChangedFilesAsync(plain, Sessions, new string('a', 40)));

        string repo = NewRepository();
        Write(repo, "a.txt", "a\n");
        var result = await WorkingTreeSnapshots.ChangedFilesAsync(repo, Sessions, new string('a', 40));
        Assert.Equal(SnapshotStatus.Failed, result.Status);
        Assert.NotEmpty(result.Text);
    }

    [Fact]
    public void DisplayLinesKeepTabsAndWholeLongLines()
    {
        string longLine = "+" + new string('x', 5000);
        Assert.Equal(["a\tb", longLine, "c__", "d"],
            WorkingTreeSnapshots.DisplayLines("a\tb\r\n" + longLine + "\nc\r\u0007\r\nd\r"));
        Assert.Empty(WorkingTreeSnapshots.DisplayLines(""));
    }

    [Fact]
    public async Task UnreadableFileIsLeftOutOfTheSnapshotAndDiffStillWorks()
    {
        if (OperatingSystem.IsWindows()) return;
        string repo = NewRepository();
        Write(repo, "a.txt", "a\n");
        Write(repo, "locked.txt", "secret\n");
        string locked = Path.Combine(repo, "locked.txt");
        UnixFileMode mode = File.GetUnixFileMode(locked);
        try
        {
            File.SetUnixFileMode(locked, UnixFileMode.None);
            string baseline = await CaptureAsync(repo);
            Assert.Equal(["a.txt"], TreePaths(repo, baseline));

            Write(repo, "a.txt", "b\n");
            var lines = WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline));
            Assert.Equal(["diff --git a/a.txt b/a.txt"], lines.Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)));
            Assert.Contains("+b", lines);
        }
        finally { File.SetUnixFileMode(locked, mode); }
    }

    [Fact]
    public async Task UntrackedNestedRepositoryWithoutACommitIsLeftOutAndDiffStillWorks()
    {
        string repo = NewRepository();
        Write(repo, "a.txt", "a\n");
        string nested = Path.Combine(repo, "nested");
        Directory.CreateDirectory(nested);
        TestGit.Run(nested, "init", "-q");
        Write(repo, Path.Combine("nested", "n.txt"), "n\n");

        string baseline = await CaptureAsync(repo);
        Assert.Equal(["a.txt"], TreePaths(repo, baseline));

        Write(repo, "a.txt", "b\n");
        var lines = WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline));
        Assert.Equal(["diff --git a/a.txt b/a.txt"], lines.Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task RepositoryHooksDoNotRun()
    {
        if (OperatingSystem.IsWindows()) return;
        string repo = NewRepository();
        string marker = Path.Combine(_root, "hook-ran");
        string hook = Path.Combine(repo, ".git", "hooks", "post-index-change");
        File.WriteAllText(hook, $"#!/bin/sh\ntouch '{marker}'\n");
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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
    public async Task TextconvDriversDoNotRunAndTheirCacheWritesNothing()
    {
        string repo = NewRepository();
        // The cache commits its notes, so it needs an identity: without one, a diff that runs the driver fails instead.
        TestGit.Run(repo, "config", "user.name", "Test");
        TestGit.Run(repo, "config", "user.email", "test@example.com");
        TestGit.Run(repo, "config", "diff.tc.textconv", "sed s/^/tc:/");
        TestGit.Run(repo, "config", "diff.tc.cachetextconv", "true");
        Write(repo, ".gitattributes", "*.txt diff=tc\n*.bin diff=tc\n");
        Write(repo, "a.txt", "one\n");
        File.WriteAllBytes(Path.Combine(repo, "b.bin"), [0, 1, 2, (byte)'\n']);
        TestGit.Commit(repo);
        var before = TestGit.Fingerprint(repo);

        string baseline = await CaptureAsync(repo);
        Write(repo, "a.txt", "ONE\n");
        File.WriteAllBytes(Path.Combine(repo, "b.bin"), [0, 3, 4, (byte)'\n']);
        var lines = WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline));

        Assert.Contains("-one", lines);
        Assert.Contains("+ONE", lines);
        Assert.Contains("Binary files a/b.bin and b/b.bin differ", lines);
        Assert.DoesNotContain(lines, line => line.Contains("tc:", StringComparison.Ordinal));
        Assert.Equal(before, TestGit.Fingerprint(repo));

        // The driver and its cache are live: a plain git diff runs the driver and writes the notes ref.
        var plain = TestGit.Run(repo, "diff", "--no-color", "--no-ext-diff").Split('\n');
        Assert.Contains("-tc:one", plain);
        Assert.Contains("+tc:ONE", plain);
        Assert.Contains(TestGit.Refs(repo), line => line.StartsWith("refs/notes/textconv/tc ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SubmoduleShowsAsSubprojectCommitLinesAndNoDiffRunsInsideIt()
    {
        if (OperatingSystem.IsWindows()) return;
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

    [Fact]
    public async Task SlowGitTimesOutAsAFailure()
    {
        string repo = NewRepository();
        TestGit.Run(repo, "config", "filter.slow.clean", "sleep 5");
        Write(repo, ".gitattributes", "* filter=slow\n");
        Write(repo, "a.txt", "a\n");

        var result = await WorkingTreeSnapshots.CaptureAsync(repo, Sessions, gitTimeout: TimeSpan.FromSeconds(1));

        Assert.Equal(SnapshotStatus.Failed, result.Status);
        Assert.StartsWith("git add timed out after", result.Text);
    }

    [Fact]
    public async Task Sha256RepositoryGetsA64CharacterTreeIdAndDiffs()
    {
        string repo = NewRepository("repo256", "--object-format=sha256");
        Write(repo, "a.txt", "a\n");
        TestGit.Commit(repo);
        Write(repo, "untracked.txt", "u\n");

        string baseline = await CaptureAsync(repo);
        Assert.Equal(64, baseline.Length);
        Assert.Equal(["a.txt", "untracked.txt"], TreePaths(repo, baseline));

        Write(repo, "a.txt", "b\n");
        var lines = WorkingTreeSnapshots.DisplayLines(await DiffAsync(repo, baseline));
        Assert.Equal(["diff --git a/a.txt b/a.txt"], lines.Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)));
        Assert.Contains("-a", lines);
        Assert.Contains("+b", lines);
    }

    [Fact]
    public async Task CancellationThrows()
    {
        string repo = NewRepository();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkingTreeSnapshots.CaptureAsync(repo, Sessions, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkingTreeSnapshots.CheckAsync(repo, cancelled.Token));
    }
}

/// <summary>Runs real git for tests; commits use a fixed identity and no signing.</summary>
internal static class TestGit
{
    public static string Run(string directory, params string[] arguments) => Run(directory, null, arguments);

    public static string Run(string directory, IReadOnlyDictionary<string, string>? environment, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} exited {process.ExitCode}: {stderr.Result}");
        return stdout;
    }

    public static void Commit(string repo)
    {
        Run(repo, "add", "-A");
        Run(repo, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
            "commit", "-q", "-m", "test");
    }

    /// <summary>The paths of a snapshot tree, read through the session folder's object store.</summary>
    public static string LsTree(string repo, string sessionFolder, string tree) =>
        Run(repo, new Dictionary<string, string>
        {
            ["GIT_OBJECT_DIRECTORY"] = WorkingTreeSnapshots.ObjectStorePath(sessionFolder),
            ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = Path.Combine(repo, ".git", "objects")
        }, "ls-tree", "-r", "--name-only", tree);

    /// <summary>Whether the session folder's object store holds a loose object with this id.</summary>
    public static bool StoreHas(string sessionFolder, string id) =>
        File.Exists(Path.Combine(WorkingTreeSnapshots.ObjectStorePath(sessionFolder), id[..2], id[2..]));

    /// <summary>Every directory and file under the repository's <c>.git</c>, with each file's SHA-256.</summary>
    public static List<string> Fingerprint(string repo)
    {
        string git = Path.Combine(repo, ".git");
        return Directory.EnumerateFileSystemEntries(git, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(git, path) + (Directory.Exists(path) ? "/"
                : " " + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Every ref of the repository with the object it points at, listed even when that object is missing.</summary>
    public static List<string> Refs(string repo) =>
        Lines(Run(repo, "for-each-ref", "--format=%(refname) %(objectname)"));

    /// <summary>Every file under the repository's <c>.git/logs</c>, each with its content.</summary>
    public static List<string> Reflogs(string repo)
    {
        string logs = Path.Combine(repo, ".git", "logs");
        if (!Directory.Exists(logs)) return [];
        return Directory.EnumerateFiles(logs, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(logs, path).Replace('\\', '/') + "\n" + File.ReadAllText(path))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The id of every object in the repository's object store, loose or packed.</summary>
    public static List<string> Objects(string repo) =>
        Lines(Run(repo, "cat-file", "--batch-all-objects", "--batch-check=%(objectname)"));

    private static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToList();
}
