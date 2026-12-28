using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Tools;
using static CodeNinja.Tests.Cli.ReplDiffTests;

namespace CodeNinja.Tests.Cli;

[Collection("SequentialCli")]
public sealed partial class ReplUndoTests : IDisposable
{
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-undo-").FullName);
    private readonly string? _previousProject = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");
    private readonly string? _previousState = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly HermeticUserConfig _home;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private readonly List<string[]> _answers = [];
    private readonly List<string> _requests = [];
    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Recovery => Path.Combine(Sessions, "undo-recovery.json");
    private string Folder => Path.ChangeExtension(SessionFiles.Single(Sessions), ".undo");
    private string Output => _out + "\n" + _error;
    private Repl _active = null!;

    private string TranscriptHash()
    {
        var history = _active.ReadTurns();
        return history.Fingerprint(history.SourceLength);
    }

    private string FileAt(string path) => Path.Combine(Project, path);
    private string Read(string path) => File.ReadAllText(FileAt(path));
    private void Put(string path, string value) => File.WriteAllText(FileAt(path), value);
    private void Write(string path, string text) => _answers.Add([ToolCall(Guid.NewGuid().ToString(), "Write", new { file_path = FileAt(path), content = text })]);
    private void Delete(string path) => _answers.Add([ToolCall(Guid.NewGuid().ToString(), "Delete", new { file_path = FileAt(path) })]);
    private void Answer() => _answers.Add([Content("Finished.")]);

    public ReplUndoTests()
    {
        _home = new HermeticUserConfig(_root);
        Directory.CreateDirectory(Project);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(_root, "state"));
    }

    public void Dispose()
    {
        _home.Dispose();
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _previousProject);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _previousState);
        TestGit.DeleteTempTree(_root);
    }

    private sealed class Input(string script, Action<string>? before) : StringReader(script)
    {
        public override string? ReadLine()
        {
            var line = base.ReadLine();
            if (line != null) before?.Invoke(line);
            return line;
        }
    }

    private async Task Run(string script, Action<string>? before = null, Action<string, string>? fault = null,
        bool restricted = false, bool failBind = false, string? resume = null, bool oneShot = false, HarnessSettings? harness = null,
        string[]? sensitiveFiles = null)
    {
        var primary = new Profile("p", Model: "m", Endpoint: "https://example.invalid", ApiKey: "fixture", PromptVariant: "glm");
        var settings = new Settings(DefaultProfile: "p", Profiles: [primary], Search: new SearchSettings(SensitiveFiles: sensitiveFiles ?? ["private.*"]),
            Jev: new JevSettings(ApiKey: ""), Harness: harness) { Restricted = restricted };
        var handler = new ScriptedHandler(_answers.ToArray());
        _answers.Clear();
        var terminal = new ConsoleTerminal(new Input(script, before), _out, _error, width: 120);
        var bindings = 0;
        await using var repl = await TestRepl.CreateAsync(Project, settings, primary, terminal, new ReplOptions
        {
            SessionFolder = Sessions, ProfileName = "p", InitialMode = AgentMode.Edit, UserHomeOverride = _home.Home,
            XdgConfigHomeOverride = _home.ConfigHome,
            ClientFactory = p => failBind && bindings++ > 0 ? throw new IOException("failed bind") : new ChatCompletionsClient(new HttpClient(handler), p)
        });
        _active = repl;
        repl.CheckpointFault = fault;
        if (resume != null) Assert.True(await repl.ResumeAsync(resume, null));
        Assert.Equal(0, oneShot ? await repl.RunOneShotAsync(script) : await repl.RunAsync());
        _requests.AddRange(handler.Bodies);
    }

    private void Setup()
    {
        TestGit.Run(Project, "init", "-q");
        Put("a.txt", "committed\n");
        Put("b.txt", "b\n");
        Put(".gitignore", "ignored/\n");
        TestGit.Commit(Project);
        Put("a.txt", "staged\n");
        TestGit.Run(Project, "add", "a.txt");
        Put("a.txt", "dirty\n");
    }

    [Fact]
    public async Task RewindFilesAcrossResumeRestoresDirtyBytesAndLeavesIndexRefsAndUnrelatedEditsAlone()
    {
        Setup();
        var git = TestGit.Fingerprint(Project);
        Write("a.txt", "first\n");
        Write("new.txt", "brand new\n");
        Answer();
        Write("a.txt", "second\n");
        Delete("b.txt");
        Answer();
        await Run("one\ntwo\n");
        var session = SessionFiles.Single(Sessions);
        string? transcript = null;
        Put("later", "mine");
        _out.GetStringBuilder().Clear();
        var second = 0;
        await Run("/diff 1\n/diff last\n/rewind\n1\nfiles\n", line =>
        {
            if (line == "/diff 1") transcript = TranscriptHash();
            if (line == "/diff last") second = _out.ToString().Length;
            if (line == "/rewind")
            {
                Assert.Equal("second\n", Read("a.txt"));
                Assert.True(File.Exists(FileAt("new.txt")));
                Assert.False(File.Exists(FileAt("b.txt")));
                Assert.DoesNotContain("brand new", _out.ToString()[second..]);
                Assert.Contains("-first", _out.ToString()[second..]);
                Assert.Contains("+second", _out.ToString()[second..]);
            }
        }, resume: SessionFiles.IdOf(session));
        Assert.Contains("-dirty", _out.ToString()[..second]);
        Assert.Contains("added new.txt", _out.ToString()[..second]);
        Assert.DoesNotContain("removed b.txt", _out.ToString()[..second]);
        Assert.Contains("removed b.txt", Output);
        Assert.Contains("Restored verified files", Output);
        Assert.Equal("dirty\n", Read("a.txt"));
        Assert.Equal("b\n", Read("b.txt"));
        Assert.Equal("mine", Read("later"));
        Assert.False(File.Exists(FileAt("new.txt")));
        Assert.Equal(git, TestGit.Fingerprint(Project));
        Assert.Equal(transcript, WorkingTreeSnapshots.Digest(File.ReadAllBytes(session)));
        Assert.Single(SessionFiles.All(Sessions));
        Assert.Equal(6, _requests.Count);
    }

    [Theory]
    [InlineData("both")]
    [InlineData("conversation")]
    public async Task UndoCanBranchBeforeFirstPromptWithoutReplayingIt(string answer)
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        Answer();
        string? original = null;
        string? saved = null;
        await Run($"first private prompt\n/undo\n{answer}\n/diff\nnext prompt\n", line =>
        {
            if (line != "/undo") return;
            original = SessionFiles.Single(Sessions);
            saved = TranscriptHash();
        });
        Assert.Contains("Branched into", Output);
        Assert.Contains("No changes since the session started.", Output);
        Assert.Equal(answer == "both" ? "dirty\n" : "changed", Read("a.txt"));
        Assert.Equal(saved, WorkingTreeSnapshots.Digest(File.ReadAllBytes(original!)));
        var branch = Assert.Single(SessionFiles.All(Sessions), p => p != original);
        var link = Assert.Single(SessionFiles.Events(branch, "fork"));
        Assert.True(link.GetProperty("before").GetBoolean());
        Assert.Equal(0, link.GetProperty("units").GetInt32());
        Assert.DoesNotContain("first private prompt", _requests.Last());
        Assert.DoesNotContain("/undo", _requests.Last());
        Assert.Contains("next prompt", _requests.Last());
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("yes\n")]
    [InlineData("f\n")]
    [InlineData("cancel\n")]
    public async Task NoImplicitOrAbbreviatedDestructiveChoice(string answer)
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        await Run("one\n/undo\n" + answer);
        Assert.Contains("Rewind canceled", Output);
        Assert.Contains("external services", Output);
        Assert.Equal("changed", Read("a.txt"));
        Assert.Single(SessionFiles.All(Sessions));
        Assert.False(File.Exists(Recovery));
    }

    [Fact]
    public async Task ConcurrentEditAfterPreviewBlocksEverythingIncludingCombinedBranch()
    {
        Setup();
        Write("a.txt", "changed");
        Write("new", "created");
        Answer();
        await Run("one\n/undo\nboth\n", line => { if (line == "both") Put("new", "mine"); });
        Assert.Equal("mine", Read("new"));
        Assert.Equal("changed", Read("a.txt"));
        Assert.Contains("Conflict: new", Output);
        Assert.DoesNotContain("Restored verified", Output);
        Assert.Single(SessionFiles.All(Sessions));
    }

    [Fact]
    public async Task GapBeforeFirstWriteToATargetAlsoBlocksTheWholeRange()
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        Write("b.txt", "later");
        Answer();
        await Run("one\ntwo\n/rewind 1\nfiles\n", line => { if (line == "two") Put("b.txt", "outside"); });
        Assert.Contains("gap between checkpoints", Output);
        Assert.Equal("changed", Read("a.txt"));
        Assert.Equal("later", Read("b.txt"));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("publish")]
    public async Task CaptureFailureLeavesNoUsableCheckpoint(string stage)
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        await Run("one\n/undo\nboth\n", fault: (name, _) => { if (stage == name) throw new IOException("injected capture failure"); });
        Assert.Contains("injected capture failure", Output);
        Assert.Contains("No file coverage", Output);
        Assert.Equal("changed", Read("a.txt"));
        Assert.Single(SessionFiles.All(Sessions));
        Assert.False(Directory.Exists(Folder) && Directory.EnumerateFiles(Folder, "*.json").Any());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureRollsBackOrNamesUnresolvedFilesAndRetainsJournal(bool failRollback)
    {
        Setup();
        Write("a.txt", "changed");
        Write("b.txt", "also changed");
        Answer();
        await Run("one\n/undo\nboth\n", fault: (name, path) =>
        {
            if (name == "write" && path == "b.txt" || failRollback && name == "rollback") throw new IOException("test failure");
        });
        Assert.DoesNotContain("Restored verified files", Output);
        Assert.Equal("also changed", Read("b.txt"));
        Assert.Equal(failRollback ? "dirty\n" : "changed", Read("a.txt"));
        Assert.Single(SessionFiles.All(Sessions));
        Assert.Equal(failRollback, File.Exists(Recovery));
        if (!failRollback) return;
        Assert.Contains("Unresolved: a.txt", Output);
        Assert.Contains(Recovery, Output);
        using var recovery = JsonDocument.Parse(File.ReadAllText(Recovery));
        var hash = recovery.RootElement.GetProperty("Targets")[0].GetProperty("After").GetProperty("Hash").GetString();
        Assert.Equal("changed", File.ReadAllText(Path.Combine(Folder, hash + ".blob")));
    }

    [Fact]
    public async Task BinaryDeleteExecutableBitsAndRenamePairAreReversibleAfterOneShot()
    {
        Setup();
        byte[] binary = [0, 0xff, 1, 0, 0xfe, 2];
        File.WriteAllBytes(FileAt("binary"), binary);
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(FileAt("binary"), mode);
        Delete("binary");
        Delete("b.txt");
        Write("renamed", "b\n");
        Answer();
        await Run("one shot", oneShot: true);
        var id = SessionFiles.IdOf(SessionFiles.Single(Sessions));
        await Run("/edit\n/undo\nfiles\n", resume: id);
        Assert.Contains("Binary or large file", Output);
        Assert.Contains("Restored verified files", Output);
        Assert.Equal(binary, File.ReadAllBytes(FileAt("binary")));
        if (!OperatingSystem.IsWindows()) Assert.Equal(mode, File.GetUnixFileMode(FileAt("binary")));
        Assert.Equal("b\n", Read("b.txt"));
        Assert.False(File.Exists(FileAt("renamed")));
    }

    [Fact]
    public async Task MixedCaseDiffLastPreviewsOnlyTheLatestTurn()
    {
        Setup();
        Answer();
        Write("a.txt", "latest");
        Answer();
        await Run("one\ntwo\n/DiFf LaSt\n");
        Assert.Contains("Preview turns 2–2", Output);
        Assert.DoesNotContain("Usage: /diff", Output);
        Assert.DoesNotContain("Rewind what?", Output);
        Assert.Equal("latest", Read("a.txt"));
    }

    [Fact]
    public async Task ClosedUnignoredChatIsNotRecordedAsAnUnattributedChange()
    {
        Setup();
        var chats = SessionChat.FolderFor(Project);
        Directory.CreateDirectory(chats);
        File.WriteAllText(Path.Combine(chats, ".gitignore"), string.Empty);
        Write("a.txt", "changed");
        Answer();
        await Run("one\n/undo\nfiles\n", fault: (stage, _) =>
        {
            if (stage != "after") return;
            using var chat = new SessionChat(chats, "other", new SessionChatLimits(100, 10, 10));
            Assert.Null(chat.Post("agent-1", "private-message", null).Error);
        });
        Assert.Contains("private-message", File.ReadAllText(SessionChat.PathFor(chats, "other")));
        Assert.DoesNotContain("private-message", Output);
        Assert.Contains("Restored verified files", Output);
        Assert.Equal("dirty\n", Read("a.txt"));
        Assert.All(Directory.GetFiles(Folder), file => Assert.DoesNotContain("private-message", File.ReadAllText(file)));
    }

    [Fact]
    public void CheckpointExclusionsCoverSensitiveAliasesAndNestedCodeNinjaDirectories()
    {
        var sensitive = new SensitiveFiles(Project, ["*.token", "/config/Caf\u00e9/*", "plain-??.txt"]);
        bool Excluded(string path) => WorkingTreeSnapshots.SensitivePath(sensitive, path);
        Assert.True(Excluded("sub/APP.TOKEN"));
        Assert.True(Excluded("Config/Cafe\u0301/record"));
        Assert.True(Excluded("plain-e\u0301.txt")); // '?' still counts code units in the raw name.
        Assert.False(Excluded("sub/Config/Cafe\u0301/record"));
        Assert.True(Excluded(".CodeNinja/CHATS/old-session.jsonl"));
        Assert.Throws<IOException>(() => WorkingTreeSnapshots.CheckPath(Project, ".codeninja/chats/new.jsonl", sensitive, allowMissingParents: true));
        Assert.True(Excluded("sub/.codeninja/chats/file"));
        Assert.True(Excluded(".codeninja/chats-notes.txt"));
        Assert.False(Excluded(".codeninja-example/chats/file"));
        if (OperatingSystem.IsMacOS())
        {
            Assert.True(Excluded(".\u017fsh/config")); // APFS folds long s to s.
            var folded = new SensitiveFiles(Project, ["Stra\u00dfe.*"]);
            Assert.True(WorkingTreeSnapshots.SensitivePath(folded, "STRASSE.txt"));
            Assert.False(folded.IsSensitive("STRASSE.txt")); // Search is unchanged.
        }
    }

    [Theory]
    [InlineData(".ENV\u0303.prod")]
    [InlineData(".codeninja/settings\u0301.json")]
    public void CheckpointBuiltInsStillMatchBeforeNormalization(string path)
    {
        Assert.True(WorkingTreeSnapshots.SensitivePath(new SensitiveFiles(Project), path));
    }

    [Theory]
    [InlineData("/Caf\u00e9/??.txt", "Cafe\u0301/e\u0301.txt", "Cafe\u0301/abc.txt", false)]
    [InlineData("/STRASSE/?.txt", "Stra\u00dfe/\u00df.txt", "Stra\u00dfe/ab.txt", true)]
    public void CheckpointDirectoryAliasesKeepRawWildcardWidths(string pattern, string path, string tooLong, bool needsMacFold)
    {
        var sensitive = new SensitiveFiles(Project, [pattern]);
        Assert.Equal(!needsMacFold || OperatingSystem.IsMacOS(), WorkingTreeSnapshots.SensitivePath(sensitive, path));
        Assert.False(WorkingTreeSnapshots.SensitivePath(sensitive, tooLong));
        Assert.False(WorkingTreeSnapshots.SensitivePath(sensitive, "sub/" + path));
        Assert.False(sensitive.IsSensitive(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CheckpointSensitivePatternAliasesApplyAtCaptureAndOnResume(bool atCapture)
    {
        Setup();
        const string path = "Config/Stra\u00dfe/Cafe\u0301.txt";
        Directory.CreateDirectory(FileAt("Config/Stra\u00dfe"));
        var spelling = Directory.Exists(FileAt("Config/strasse")) ? "strasse" : "stra\u00dfe";
        string[] patterns = [$"/config/{spelling}/caf\u00e9.*"];
        Write(path, "withheld-record");
        Write("a.txt", "changed");
        Answer();
        await Run("one\n", sensitiveFiles: atCapture ? patterns : null);
        var id = SessionFiles.IdOf(SessionFiles.Single(Sessions));
        _out.GetStringBuilder().Clear();
        _error.GetStringBuilder().Clear();
        await Run("/edit\n/diff last\n/undo\nfiles\n", resume: id, sensitiveFiles: patterns);
        Assert.Equal("withheld-record", Read(path));
        Assert.DoesNotContain("withheld-record", Output);
        if (atCapture)
        {
            Assert.Contains("(sensitive)", Output);
            Assert.Contains("Restored verified files", Output);
            Assert.Equal("dirty\n", Read("a.txt"));
            Assert.All(Directory.GetFiles(Folder), file => Assert.DoesNotContain("withheld-record", File.ReadAllText(file)));
        }
        else
        {
            Assert.Contains("now sensitive", Output);
            Assert.DoesNotContain("Restored verified files", Output);
            Assert.Equal("changed", Read("a.txt"));
        }
    }

    [Fact]
    public Task NoFilterExecutionOrIgnoredSensitiveNestedContentInCheckpoints() => VerifyExclusionsAsync(link: false);

    [Search.SymlinkFact]
    public Task NoFilterExecutionOrIgnoredSensitiveNestedOrLinkedContentInCheckpoints() => VerifyExclusionsAsync(link: true);

    private async Task VerifyExclusionsAsync(bool link)
    {
        Setup();
        var nested = Directory.CreateDirectory(FileAt("nested")).FullName;
        TestGit.Run(nested, "init", "-q");
        Put("nested/a", "nested private");
        TestGit.Commit(nested);
        Directory.CreateDirectory(FileAt("ignored"));
        Put(".git/info/exclude", "info.txt\n");
        Put(".gitattributes", "*.txt filter=marker diff=marker\n");
        foreach (var key in new[] { "filter.marker.clean", "filter.marker.process", "diff.marker.textconv", "diff.external", "core.fsmonitor" })
            TestGit.Run(Project, "config", key, "touch should-not-run");
        Put(".env.prod", "before-secret");
        if (link) File.CreateSymbolicLink(FileAt("link"), FileAt(".env.prod"));
        var git = TestGit.Fingerprint(Project);
        foreach (var name in new[] { "ignored/x", "private.xyz", "info.txt", ".env.prod", "nested/a" }) Write(name, "withheld-secret");
        Write("a.txt", "undo me");
        Answer();
        await Run("do work\n/undo\nfiles\n");
        Assert.Contains("excluded .env.prod (sensitive)", Output);
        if (link) Assert.Contains("excluded link (link or special file)", Output);
        Assert.Contains("excluded private.xyz (sensitive)", Output);
        Assert.Contains("excluded nested (nested repository)", Output);
        Assert.Contains("excluded info.txt (ignored)", Output);
        Assert.Contains("excluded ignored (ignored)", Output);
        Assert.Equal("dirty\n", Read("a.txt"));
        Assert.Equal("withheld-secret", Read(".env.prod"));
        Assert.Equal("withheld-secret", Read("nested/a"));
        Assert.Equal(git, TestGit.Fingerprint(Project));
        Assert.False(File.Exists(FileAt("should-not-run")));
        Assert.All(Directory.GetFiles(Folder), file =>
        {
            Assert.DoesNotContain("withheld-secret", File.ReadAllText(file));
            Assert.DoesNotContain("before-secret", File.ReadAllText(file));
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        });
    }

    [Search.SymlinkFact]
    public async Task SymbolicLinkSubstitutionOfMissingParentTargetCannotEscapeOrPartiallyRestore()
    {
        Setup();
        Directory.CreateDirectory(FileAt("sub"));
        Put("sub/x", "original");
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        Write("a.txt", "changed");
        Delete("sub/x");
        Answer();
        await Run("one\n/undo\nfiles\n", line =>
        {
            if (line != "files") return;
            Directory.Delete(FileAt("sub"));
            Directory.CreateSymbolicLink(FileAt("sub"), outside);
        });
        Assert.Equal("changed", Read("a.txt"));
        Assert.Empty(Directory.GetFiles(outside));
        Assert.Contains("sub/x", Output);
        Assert.DoesNotContain("Restored verified files", Output);
    }

    [Theory]
    [InlineData("between")]
    [InlineData("confirmation")]
    [InlineData("staged")]
    public async Task ReplacedDirectoryCannotReceiveADeletedFileEvenWhenTheNameIsFree(string when)
    {
        Setup();
        Directory.CreateDirectory(FileAt("sub"));
        Put("sub/x", "original");
        Write("a.txt", "changed");
        Delete("sub/x");
        Answer();
        Answer();
        var writes = 0;
        await Run("one\ntwo\n/rewind 1\nboth\n", line =>
        {
            if (when == "between" && line == "two" || when == "confirmation" && line == "both") Replace();
        }, (stage, _) =>
        {
            if (when == "staged" && stage == "staged") Replace();
            if (stage == "write") writes++;
        });
        Assert.Equal(0, writes);
        Assert.Equal("changed", Read("a.txt"));
        Assert.Empty(Directory.GetFiles(FileAt("sub")));
        Assert.Contains("sub/x", Output);
        Assert.DoesNotContain("Restored verified files", Output);
        Assert.Single(SessionFiles.All(Sessions));
        Assert.False(File.Exists(Recovery));

        void Replace()
        {
            Directory.Move(FileAt("sub"), Path.Combine(_root, "moved"));
            Directory.CreateDirectory(FileAt("sub"));
        }
    }

    [Theory]
    [InlineData("ignore")]
    [InlineData("branch")]
    public async Task RecheckGitMetadataAndExclusionsAfterStagingBeforeAnyMutation(string what)
    {
        Setup();
        Write("a.txt", "changed");
        Write("z", "added");
        Answer();
        var writes = 0;
        await Run("one\n/undo\nboth\n", fault: (stage, _) =>
        {
            if (stage == "write") writes++;
            if (stage != "staged") return;
            if (what == "ignore") Put(".git/info/exclude", "z\n");
            else TestGit.Run(Project, "symbolic-ref", "HEAD", "refs/heads/another");
        });
        Assert.Equal(0, writes);
        Assert.Equal("changed", Read("a.txt"));
        Assert.Equal("added", Read("z"));
        Assert.Single(SessionFiles.All(Sessions));
        Assert.False(File.Exists(Recovery));
        Assert.Contains("/undo failed:", Output);
    }

    [Fact]
    public async Task HardLinksAreNeverOpenedForCheckpointData()
    {
        Setup();
        File.CreateHardLink(Path.Combine(_root, "other"), FileAt("a.txt"));
        Assert.True(File.Exists(FileAt("a.txt")));
        var snapshot = await WorkingTreeSnapshots.CaptureTurnAsync(Project, new SensitiveFiles(Project), default);
        Assert.Equal("link or special file", snapshot.Tree.Excluded["a.txt"]);
        Assert.DoesNotContain(snapshot.Objects.Values, contents => Encoding.UTF8.GetString(contents) == "dirty\n");
    }

    [Session.PlatformFact(Session.Needs.Unix)] // A filesystem FIFO is a Unix special file.
    public async Task FifosAreNeverOpenedForCheckpointData()
    {
        Setup();
        await TestFifo.CreateAsync(FileAt("pipe"));
        var snapshot = await WorkingTreeSnapshots.CaptureTurnAsync(Project, new SensitiveFiles(Project), default);
        Assert.Equal("link or special file", snapshot.Tree.Excluded["pipe"]);
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("blob")]
    [InlineData("lock")]
    [InlineData("active-checkpoint")]
    [InlineData("journal")]
    [InlineData("gitignore")]
    [InlineData("replacement")]
    public async Task RevalidatePrivateDataAndProjectBeforeMutatingAnyFile(string what)
    {
        Setup();
        Write("a.txt", "changed");
        Write("z", "added");
        Answer();
        FileStream? held = null;
        try
        {
            await Run("one\n/undo\nboth\n", line =>
            {
                if (line != "both") return;
                switch (what)
                {
                    case "manifest": File.Delete(Directory.GetFiles(Folder, "*.json").Single()); break;
                    case "blob": File.WriteAllText(Directory.GetFiles(Folder, "*.blob").First(), "tampered"); break;
                    case "lock": held = File.Open(Path.Combine(Sessions, "undo.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); break;
                    case "active-checkpoint": held = File.Open(Path.Combine(Sessions, "undo.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite); break;
                    case "journal": File.WriteAllText(Recovery, "pending"); break;
                    case "gitignore": Put(".gitignore", "z\n"); break;
                    case "replacement": Put("replacement", "added"); File.Move(FileAt("replacement"), FileAt("z"), overwrite: true); break;
                }
            });
        }
        finally { held?.Dispose(); }
        Assert.Equal("changed", Read("a.txt"));
        Assert.Equal("added", Read("z"));
        Assert.Single(SessionFiles.All(Sessions));
        Assert.DoesNotContain("Restored verified files", Output);
        Assert.Contains("/undo failed:", Output);
    }

    [Fact]
    public async Task AnUnattributedConcurrentChangeIsPreviewOnlyAndBlocksTheWholeSelection()
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        await Run("one\n/undo\nfiles\n", fault: (stage, _) => { if (stage == "after") Put("mine", "human"); });
        Assert.Contains("added mine", Output);
        Assert.Contains("conflict mine: ambiguous ownership", Output);
        Assert.Equal("human", Read("mine"));
        Assert.Equal("changed", Read("a.txt"));
        Assert.DoesNotContain("Restored verified files", Output);
    }

    [Theory]
    [InlineData("ask")]
    [InlineData("plan")]
    public async Task FileChoiceDoesNotBypassMode(string mode)
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        await Run($"one\n/{mode}\n/undo\nboth\n");
        Assert.Contains("edit permissions", Output);
        Assert.Equal("changed", Read("a.txt"));
        Assert.Single(SessionFiles.All(Sessions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConversationOnlyNeedsNeitherGitNorTrust(bool restricted)
    {
        if (restricted) Setup();
        Answer();
        await Run("one\n/diff last\n/undo\nconversation\n", restricted: restricted);
        Assert.Contains("No file coverage", Output);
        Assert.Contains("Branched into", Output);
        Assert.Empty(Directory.GetDirectories(_root, "*.undo", SearchOption.AllDirectories));
        if (restricted) Assert.Contains("/diff requires project trust", Output);
        Assert.Single(_requests);
    }

    [Fact]
    public async Task LinkedWorktreeUsesItsOwnMetadataWithoutChangingCommonRepository()
    {
        var main = Directory.CreateDirectory(Path.Combine(_root, "main")).FullName;
        TestGit.Run(main, "init", "-q");
        File.WriteAllText(Path.Combine(main, "file"), "base");
        TestGit.Commit(main);
        TestGit.Run(main, "worktree", "add", "--detach", Project);
        var marker = Read(".git");
        var git = TestGit.Fingerprint(main);
        Write("file", "modified");
        Answer();
        await Run("one\n/undo\nfiles\n");
        Assert.Contains("Restored verified files", Output);
        Assert.Equal("base", Read("file"));
        Assert.Equal(marker, Read(".git"));
        Assert.Equal("base", File.ReadAllText(Path.Combine(main, "file")));
        Assert.Equal(git, TestGit.Fingerprint(main));
    }

    [Fact]
    public async Task DefaultPlanApprovalDoesNotClaimAWriteAcrossAnInterveningEditAtTheOffer()
    {
        Setup();
        Write(".agents/plans/work.md", "work");
        Answer();
        Write("a.txt", "implemented");
        Answer();
        await Run("/plan\nmake a plan\nyes\n/undo\nfiles\n", line => { if (line == "yes") Put("a.txt", "mine"); });
        Assert.Contains("conflict a.txt: ambiguous ownership", Output);
        Assert.DoesNotContain("Restored verified files", Output);
        Assert.Equal("implemented", Read("a.txt"));
        Assert.True(File.Exists(FileAt(".agents/plans/work.md")));
    }

    [Fact]
    public async Task DefaultPlanApprovalCannotPublishAnExtendedCheckpointWithoutReacquiringTheLease()
    {
        Setup();
        Write(".agents/plans/work.md", "work");
        Answer();
        Write("a.txt", "implemented");
        Answer();
        FileStream? held = null;
        try
        {
            await Run("/plan\nmake a plan\nyes\n/undo\nfiles\n", line =>
            {
                if (line == "yes") held = File.Open(Path.Combine(Sessions, "undo.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (line == "/undo") held?.Dispose();
            });
        }
        finally { held?.Dispose(); }
        Assert.Contains("Turn checkpoint unavailable", Output);
        Assert.Contains("No file coverage", Output);
        Assert.Equal("implemented", Read("a.txt"));
        Assert.Single(Directory.GetFiles(Folder, "turn-1-*.json")); // Only the shorter pre-approval reply.
    }

    [Theory]
    [InlineData("yes", false)]
    [InlineData("implement it now", true)]
    public async Task PlanCheckpointsFollowExactlyTheConversationBoundaries(string approval, bool separate)
    {
        Setup();
        const string plan = ".agents/plans/work.md";
        Write(plan, "do work");
        Answer();
        Write("a.txt", "implemented");
        Answer();
        await Run($"/plan\nmake a plan\n{approval}\n/undo\nfiles\n", line =>
        {
            if (line != approval) return;
            // While the question is open, a restore in a different session must be able to take the lease.
            using var exclusive = File.Open(Path.Combine(Sessions, "undo.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        });
        Assert.Contains(separate ? "Preview turns 2–2" : "Preview turns 1–1", Output);
        Assert.Contains("Restored verified files", Output);
        Assert.Equal(separate, File.Exists(FileAt(plan)));
        Assert.Equal("dirty\n", Read("a.txt"));
    }

    [Fact]
    public async Task RewindNeverSkipsAMissingIntermediateCheckpoint()
    {
        Setup();
        Write("a.txt", "first");
        Answer();
        Answer();
        Write("b.txt", "last");
        Answer();
        await Run("one\ntwo\nthree\n/rewind 1\nboth\n", line =>
        {
            if (line == "/rewind 1") File.Delete(Directory.GetFiles(Folder, "turn-2-*.json").Single());
        });
        Assert.Contains("checkpoint for turn 2", Output);
        Assert.Equal("first", Read("a.txt"));
        Assert.Equal("last", Read("b.txt"));
        Assert.Single(SessionFiles.All(Sessions));
    }

    [Fact]
    public async Task LockedPostImageBlocksEarlierSortedTargetsAndDoesNotStage()
    {
        Setup();
        Write("a.txt", "a");
        Write("b.txt", "b");
        Answer();
        FileStream? writer = null;
        try
        {
            await Run("one\n/undo\nfiles\n", line =>
            {
                if (line == "files") writer = File.Open(FileAt("b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
        }
        finally { writer?.Dispose(); }
        Assert.Equal("a", Read("a.txt"));
        Assert.Equal("b", Read("b.txt"));
        Assert.DoesNotContain("Restored verified", Output);
        Assert.False(File.Exists(Recovery));
    }

    [Fact]
    public async Task RollbackCannotRecreateAnAdditionInsideAReplacedRoot()
    {
        Setup();
        Write("added", "new");
        Write("b.txt", "also changed");
        Answer();
        await Run("one\n/undo\nfiles\n", fault: (stage, path) =>
        {
            if (stage != "write" || path != "b.txt") return;
            Directory.Move(Project, Path.Combine(_root, "moved"));
            Directory.CreateDirectory(Project);
            throw new IOException("simulated failure");
        });
        Assert.False(File.Exists(FileAt("added")));
        Assert.Contains("Unresolved: added", Output);
        Assert.True(File.Exists(Recovery));
    }

    [Fact]
    public async Task RollbackCannotClobberAnInterveningEdit()
    {
        Setup();
        Write("a.txt", "changed");
        Write("b.txt", "also changed");
        Answer();
        await Run("one\n/undo\nfiles\n", fault: (stage, path) =>
        {
            if (stage != "write" || path != "b.txt") return;
            Put("a.txt", "mine");
            throw new IOException("simulated failure");
        });
        Assert.Equal("mine", Read("a.txt"));
        Assert.Equal("also changed", Read("b.txt"));
        Assert.Contains("Unresolved: a.txt", Output);
        Assert.True(File.Exists(Recovery));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("a/../outside")]
    [InlineData(".git/HEAD")]
    [InlineData("sub/.GIT/config")]
    [InlineData("/absolute")]
    [InlineData("C:/absolute")]
    [InlineData("a\\b")]
    [InlineData("x\nspoof")]
    [InlineData(".git~1/../file")]
    public void UnsafeManifestPathsAreNeverResolved(string path)
    {
        Assert.Throws<IOException>(() => WorkingTreeSnapshots.CheckPath(Project, path, new SensitiveFiles(Project)));
    }

    [Fact]
    public async Task IncompleteFinalTurnCannotSilentlySelectThePreviousCheckpoint()
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        await Run("first\n");
        var session = SessionFiles.Single(Sessions);
        using (var store = SessionStore.Open(session).Store)
        {
            var pending = new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "pending");
            PromptProvenance.RecordPrompt(pending, 0, pending.Text, null);
            store.AppendUnit(new UserExchangeUnit(pending));
            store.AppendTurnInterrupted();
        }
        await Run("/undo\n", resume: SessionFiles.IdOf(session));
        Assert.Contains("Turn 2 is incomplete", Output);
        Assert.DoesNotContain("Rewind what?", Output);
        Assert.Equal("changed", Read("a.txt"));
        Assert.Single(Directory.GetFiles(Folder, "turn-*.json"));
    }

    [Fact]
    public async Task FailedBranchBindRollsBackFilesAndLeavesOriginalUsable()
    {
        Setup();
        Write("a.txt", "changed");
        Answer();
        Answer();
        await Run("one\n/undo\nboth\nnext\n", failBind: true);
        Assert.Contains("failed bind", Output);
        Assert.Equal("changed", Read("a.txt"));
        Assert.Single(SessionFiles.All(Sessions));
        Assert.Contains("one", _requests.Last());
        Assert.False(File.Exists(Recovery));
    }
}
