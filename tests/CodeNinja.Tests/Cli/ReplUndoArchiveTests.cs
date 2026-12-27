using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

public sealed partial class ReplUndoTests
{
    private bool LinkState(string target)
    {
        try { Directory.CreateSymbolicLink(Sessions, target); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return false; }
        return true;
    }

    [Fact]
    public async Task LinkedExternalStateUsesPrivatePhysicalCheckpointFolder()
    {
        Setup();
        var physical = Directory.CreateDirectory(Path.Combine(_root, "physical")).FullName;
        if (!LinkState(physical)) return;
        Write("a.txt", "changed");
        Answer();
        await Run("one\n/undo\nfiles\n");
        Assert.Contains("Restored verified files", Output);
        Assert.Equal("dirty\n", Read("a.txt"));
        var folder = Assert.Single(Directory.GetDirectories(physical, "*.undo"));
        Assert.Single(Directory.GetFiles(folder, "*.json"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder));
    }

    [Fact]
    public async Task LinkedStateCannotRetargetAnActiveCapture()
    {
        Setup();
        var first = Directory.CreateDirectory(Path.Combine(_root, "physical")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        if (!LinkState(first)) return;
        Write("a.txt", "changed");
        Answer();
        await Run("one\n", fault: (stage, _) =>
        {
            if (stage != "after") return;
            Directory.Delete(Sessions);
            Directory.CreateSymbolicLink(Sessions, second);
        });
        Assert.Equal(second, ProjectTrust.Canonical(Sessions));
        Assert.Contains("Turn checkpoint unavailable", Output);
        Assert.Empty(Directory.GetDirectories(first, "*.undo"));
        Assert.Empty(Directory.GetDirectories(second, "*.undo"));
        Assert.Equal("changed", Read("a.txt"));
    }

    [Theory]
    [InlineData("inside")]
    [InlineData("through")]
    [InlineData("ancestor")]
    [InlineData("archive-link")]
    public async Task LinkedStateCannotCrossCheckoutOrRedirectCheckpointFolder(string kind)
    {
        Setup();
        var external = Directory.CreateDirectory(Path.Combine(_root, "physical")).FullName;
        var target = kind switch { "inside" => Project, "through" => FileAt("bridge"), "ancestor" => _root, _ => external };
        if (!LinkState(target)) return;
        if (kind == "through") Directory.CreateSymbolicLink(target, external);
        var id = Guid.NewGuid().ToString();
        if (kind == "archive-link") Directory.CreateSymbolicLink(Path.Combine(external, id + ".undo"), Project);
        using var store = SessionStore.Create(Sessions, id, () => throw new InvalidOperationException());
        await Assert.ThrowsAsync<IOException>(() => new TurnArchive(Project, store, new SensitiveFiles(Project)).BeginAsync(0, default));
        Assert.False(File.Exists(Path.Combine(target, "undo.lock")));
    }

    [Theory]
    [InlineData("Item.txt", "ITEM.TXT")]
    [InlineData("caf\u00e9.txt", "cafe\u0301.txt")]
    [InlineData("Stra\u00dfe.txt", "STRASSE.TXT")]
    public async Task OwnershipFollowsActualFileSpellingWithoutMergingDistinctFiles(string original, string requested)
    {
        Setup();
        Put(original, "original");
        var same = File.Exists(FileAt(requested));
        if (!same) Put(requested, "distinct");
        Write(requested, "changed");
        Delete(requested);
        Answer();
        await Run("one\n/undo\nfiles\n");
        Assert.Contains("Restored verified files", Output);
        Assert.Equal("original", Read(original));
        Assert.Equal(same ? "original" : "distinct", Read(requested));
        Assert.Contains(FileAt(original), Directory.GetFiles(Project));
    }

    [Fact]
    public async Task OwnershipOfNewFileUsesExistingParentsActualSpelling()
    {
        Setup();
        Directory.CreateDirectory(FileAt("Sub"));
        Write("sub/file", "new");
        Answer();
        await Run("one\n/undo\nfiles\n");
        Assert.Contains("Restored verified files", Output);
        Assert.False(File.Exists(FileAt("sub/file")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifiedIdenticalRewriteContinuesTheStampChainWithoutInventingADiff(bool laterChange)
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        Write("a.txt", "changed");
        Answer();
        if (laterChange) { Write("a.txt", "final"); Answer(); }
        string? stamp = null;
        await Run("one\ntwo\n" + (laterChange ? "three\n" : "") + "/diff 2\n/rewind 1\nfiles\n", line =>
        {
            if (line == "two") stamp = TurnNode.Inspect(FileAt("a.txt"))?.Stamp;
            if (line == (laterChange ? "three" : "/diff 2")) Assert.NotEqual(stamp, TurnNode.Inspect(FileAt("a.txt"))?.Stamp);
        });
        Assert.Contains("No eligible file changes recorded", Output);
        Assert.Contains("Restored verified files", Output);
        Assert.Equal("dirty\n", Read("a.txt"));
    }

    [Theory]
    [InlineData("early", "ambiguous ownership")]
    [InlineData("during", "ambiguous ownership")]
    [InlineData("between", "gap between checkpoints")]
    [InlineData("after", "workspace changed")]
    public async Task ExternalIdenticalRewriteStillBlocksTheWholeSelection(string when, string reason)
    {
        Setup();
        if (when != "early") Write("a.txt", "changed");
        Write("b.txt", "also changed");
        Answer();
        if (when != "during") Write("a.txt", "changed");
        Answer();
        var turns = 0;
        await Run("one\ntwo\n/rewind 1\nfiles\n", line =>
        {
            if (when == "between" && line == "two" || when == "after" && line == "/rewind 1") Replace();
        }, (stage, _) =>
        {
            if (stage == "after") turns++;
            if (stage == "after" && (when == "early" && turns == 1 || when == "during" && turns == 2)) Replace();
        });
        Assert.Contains($"conflict a.txt: {reason}", Output);
        Assert.Equal("changed", Read("a.txt"));
        Assert.Equal("also changed", Read("b.txt"));
        Assert.DoesNotContain("Restored verified files", Output);

        void Replace()
        {
            Put("replacement", Read("a.txt"));
            File.Move(FileAt("replacement"), FileAt("a.txt"), overwrite: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteOnlyHarnessNeedsDeleteOnlyForAnActualRemoval(bool netZero)
    {
        Setup();
        Write("a.txt", "changed");
        Write("new", "created");
        Answer();
        if (netZero) Delete("new");
        Answer();
        await Run("one\ntwo\n");
        var id = SessionFiles.IdOf(SessionFiles.Single(Sessions));
        await Run("/edit\n/rewind 1\nfiles\n", resume: id, harness: new HarnessSettings("custom", Tools: ["Write"]));
        Assert.Contains(netZero ? "Restored verified files" : "File restore unavailable", Output);
        Assert.Equal(netZero ? "dirty\n" : "changed", Read("a.txt"));
        Assert.Equal(!netZero, File.Exists(FileAt("new")));
    }

    [Fact]
    public async Task PreviewReportsOwnershipConflictEvenIfTheWorkspaceAlsoChanged()
    {
        Setup();
        Answer();
        await Run("one\n/undo\nfiles\n", line => { if (line == "/undo") Put("mine", "changed later"); },
            (stage, _) => { if (stage == "after") Put("mine", "unattributed"); });
        Assert.Contains("conflict mine: ambiguous ownership", Output);
        Assert.Contains("workspace changed", Output);
        Assert.Equal("changed later", Read("mine"));
    }
}
