using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>--worktree &lt;name&gt;</c> (<c>-w</c>) through <see cref="Program.Main"/> with real git: a run creates or reuses
/// the managed worktree, the session runs with it as the project root, and leaving removes a worktree the run created
/// when it has no changes and keeps it otherwise; the lock, the name rule and every usage error. Each run goes through
/// <see cref="ProgramHarness"/>, with <c>CODENINJA_PROJECT_ROOT</c> on a temporary repository whose committed
/// <c>.codeninja/settings.json</c> holds a mock profile.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineWorktreeTests : IDisposable
{
    // The absolute temp path appears twice in the managed path (state home + Git common-dir key).
    // Git for Windows rejects long `worktree add` targets even with core.longpaths enabled.
    private readonly string _root = Directory.CreateTempSubdirectory("w").FullName;
    private readonly string _repo;
    private readonly string _stateHome;
    private readonly string _commonDir;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public CommandLineWorktreeTests()
    {
        string repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".codeninja"));
        TestGit.Run(repo, "init", "-q");
        File.WriteAllText(Path.Combine(repo, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "mock",
            "providers": {
                "mock": {"endpoint": "https://mock.example.com", "apiKey": "mock-key"}
            },
            "profiles": [
                {"name": "mock", "type": "main", "provider": "mock", "model": "mock-model"}
            ]
        }
        """);
        File.WriteAllText(Path.Combine(repo, ".gitignore"), ".codeninja/settings.local.json\n");
        File.WriteAllText(Path.Combine(repo, "README.md"), "hello\n");
        TestGit.Commit(repo);

        // git reports paths with symbolic links resolved; so do the managed path and the worktree's project root.
        _repo = Path.GetFullPath(TestGit.Run(repo, "rev-parse", "--show-toplevel").Trim());
        _stateHome = Path.Combine(Path.GetDirectoryName(_repo)!, "state");
        _commonDir = TestGit.Run(_repo, "rev-parse", "--path-format=absolute", "--git-common-dir").Trim();
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _repo);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        TestGit.DeleteTempTree(_root);
    }

    /// <summary>The managed path of the worktree <paramref name="name"/>.</summary>
    private string WorktreePath(string name) => SessionPaths.GetWorktreeFolder(_commonDir, name, _stateHome);

    private string SessionFolder(string projectRoot) => SessionPaths.GetSessionFolder(projectRoot, _stateHome);

    private Task<ProgramHarness.Result> RunAsync(string[] args,
        Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>>? handler = null,
        CancellationToken cancellationToken = default) =>
        ProgramHarness.RunAsync(TrustWorktree(args), clientFactory: _ => new MockChatClient(handler), cancellationToken: cancellationToken,
            stateHome: _stateHome);

    private static string[] TrustWorktree(string[] args) =>
        args.Any(arg => arg is "-w" or "--worktree") ? ["--trust-worktree", .. args] : args;

    private sealed class MockChatClient(Func<IEnumerable<ChatMessage>, IAsyncEnumerable<ChatResponseUpdate>>? handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            (handler ?? throw new InvalidOperationException("not called"))(messages);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { Contents = [new TextContent(text)], Role = ChatRole.Assistant };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WriteThenAnswer(IEnumerable<ChatMessage> messages, string filePath)
    {
        await Task.Yield();
        if (!messages.Any(m => m.Role == ChatRole.Tool))
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("call_w", "Write", new Dictionary<string, object?> { ["file_path"] = filePath, ["content"] = "hi\n" })]
            };
            yield break;
        }
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("finished")] };
    }

    /// <summary>A first run in edit mode that writes <c>new.txt</c> in the worktree <c>feat</c>, which is then kept.</summary>
    private async Task<string> KeepWorktreeAsync()
    {
        string path = WorktreePath("feat");
        var run = await RunAsync(["-w", "feat", "-p", "first prompt", "--mode", "edit"],
            m => WriteThenAnswer(m, Path.Combine(path, "new.txt")));
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Contains($"worktree: kept {path}\n", run.Stderr);
        return path;
    }

    private bool BranchExists(string name) => TestGit.Run(_repo, "branch", "--list", name).Trim().Length > 0;

    private List<string> WorktreeList() =>
        TestGit.Run(_repo, "worktree", "list", "--porcelain").Split('\n')
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(line => Path.GetFullPath(line["worktree ".Length..]))
            .ToList();

    // A native clean status can depend on configuration the passive view deliberately does not load.
    [Fact]
    public async Task AutoCrlfCheckout_NativeCleanButPassiveDirty_KeepsTheWorktree()
    {
        TestGit.Run(_repo, "config", "core.autocrlf", "true");
        string path = WorktreePath("feat");
        string readme = Path.Combine(path, "README.md");
        var run = await RunAsync(["-w", "feat", "-p", "q"], _ =>
        {
            // Force a content check even when Git could reuse cached stat data.
            File.SetLastWriteTimeUtc(readme, DateTime.UtcNow.AddMinutes(-1));
            return Answer("ok");
        });

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.EndsWith($"worktree: kept {path}\n", run.Stderr);
        Assert.Equal("hello\r\n", File.ReadAllText(readme));
        Assert.Equal(TestGit.Run(_repo, "rev-parse", "HEAD"), TestGit.Run(path, "rev-parse", "HEAD"));
        Assert.Empty(TestGit.Run(path, "--no-optional-locks", "status", "--porcelain", "--untracked-files=all"));
        var status = await WorkingTreeSnapshots.StatusAsync(path, true, new ProcessRunOptions(), CancellationToken.None);
        Assert.Equal(0, status.ExitCode);
        Assert.Contains(" M README.md", status.StandardOutput.Split('\n'));
        Assert.True(BranchExists("feat"));
    }

    // A new worktree the model leaves alone is removed with its branch; the session ran in it, with its settings, and
    // stdout holds only the answer (or only the event stream).
    [Theory]
    [InlineData("text")]
    [InlineData("jsonl")]
    public async Task NewWorktree_NoEdits_RunsTheSessionThere_ThenRemovesItAndItsBranch_Exit0(string format)
    {
        // Gitignored files stay behind: this one would fail the run if the worktree session read it.
        File.WriteAllText(Path.Combine(_repo, ".codeninja", "settings.local.json"), """{ "defaultProfile": "nope" }""");
        string path = WorktreePath("feat");

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "-p", "q", "--output-format", format],
            _ => Answer("the answer"));

        Assert.True(exitCode == 0, stderr);
        Assert.DoesNotContain("worktree:", stdout);
        if (format == "text")
            Assert.Equal("the answer\n", stdout);
        else
            Assert.All(stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => JsonDocument.Parse(line).Dispose());
        string created = $"worktree: created {path} on new branch feat\n";
        string removed = $"worktree: removed {path} (no changes)\n";
        Assert.Contains(created, stderr);
        Assert.Contains(removed, stderr);
        Assert.True(stderr.IndexOf(created, StringComparison.Ordinal) < stderr.IndexOf(removed, StringComparison.Ordinal));
        Assert.False(Path.Exists(path));
        Assert.False(BranchExists("feat"));
        Assert.Equal([_repo], WorktreeList());
        SessionFiles.Single(SessionFolder(path));
        Assert.False(Directory.Exists(SessionFolder(_repo)));
    }

    [Fact]
    public async Task Interactive_ResumeHintIsPrintedAfterTheSessionAndWorktreeAreReleased()
    {
        string path = WorktreePath("feat");
        var hints = new List<string>();

        void CheckAtWrite(string line)
        {
            Assert.False(Path.Exists(path), "the worktree should already have been unlocked and removed");
            string sessionFile = SessionFiles.Single(SessionFolder(path));
            using var store = SessionStore.Open(sessionFile).Store;
            hints.Add(line);
        }

        Task<ProgramHarness.Result> Run(string[] args, string[] lines) => ProgramHarness.RunAsync(TrustWorktree(args),
            typedLines: lines, clientFactory: _ => new MockChatClient(_ => Answer("hi there")), stateHome: _stateHome,
            configureServices: _ => Console.SetOut(new HintObservingWriter(Console.Out, CheckAtWrite)));

        var (exitCode, stdout, stderr) = await Run(["-w", "feat"], ["hello", "/exit"]);

        Assert.True(exitCode == 0, stderr);
        Assert.Contains("hi there", stdout);
        Assert.DoesNotContain("worktree:", stdout);
        Assert.StartsWith($"worktree: created {path} on new branch feat\n", stderr);
        Assert.EndsWith($"worktree: removed {path} (no changes)\n", stderr);
        string id = SessionFiles.IdOf(SessionFiles.Single(SessionFolder(path)));
        string hint = $"Session {id}. Resume with: codeninja -w feat --resume {id}";
        Assert.Equal(hint, Assert.Single(hints));
        Assert.Contains("add --trust-project --trust-worktree only after reviewing", stdout);
        Assert.EndsWith(hint + "\n", stdout);

        // The command plus the separately opted-in grants reenters the worktree; EOF still emits the hint.
        hints.Clear();
        var resumed = await Run(["-w", "feat", "--resume", id], []);
        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        Assert.Contains($"Resumed session {id}", resumed.Stdout);
        Assert.Equal(hint, Assert.Single(hints));
        Assert.Contains(hint, resumed.Stdout);
    }

    private sealed class HintObservingWriter(TextWriter inner, Action<string> onHint) : TextWriter
    {
        public override Encoding Encoding => inner.Encoding;
        public override void Write(char value) => inner.Write(value);
        public override void Write(string? value) => inner.Write(value);

        public override void WriteLine(string? value)
        {
            if (value is not null && value.Contains(". Resume with: ", StringComparison.Ordinal))
                onHint(value);
            inner.WriteLine(value);
        }
    }

    // Inside Herdr, an interactive session in a worktree, new or resumed, reports the command that resumes it, with -w.
    [Fact]
    public async Task InsideHerdr_AnInteractiveWorktreeSession_NewOrResumed_ReportsItsResumeCommandWithTheName()
    {
        string log = Path.Combine(_root, "herdr-args");
        string herdr = TestScripts.WriteExecutable(Path.Combine(_root, "herdr"),
            $"#!/usr/bin/env bash\n{{ printf '%s|' \"$@\"; echo; }} >> {CodeNinja.Utilities.ShellQuote.Quote(log)}\n");
        bool Reported(string text) => File.Exists(log) && LockedFile.ReadAllLines(log).Any(line => line.Contains(text, StringComparison.Ordinal));

        // The harness clears the HERDR_* variables first; set once its terminal exists, they reach only this run's REPL,
        // and the harness puts the originals back afterwards.
        void InsideHerdr(ConsoleTerminal _)
        {
            Environment.SetEnvironmentVariable("HERDR_ENV", "1");
            Environment.SetEnvironmentVariable("HERDR_PANE_ID", "w9:p9");
            Environment.SetEnvironmentVariable("HERDR_BIN_PATH", herdr);
            Environment.SetEnvironmentVariable("HERDR_SOCKET_PATH", Path.Combine(_root, "herdr.sock"));
        }

        Task<ProgramHarness.Result> Run(string[] args, params string[] lines) => ProgramHarness.RunAsync(TrustWorktree(args),
            terminalInput: _ => new ReportedReader(() => Reported("|codeninja|-w|feat|--resume|"), lines),
            clientFactory: _ => new MockChatClient(_ => Answer("hi there")), stateHome: _stateHome, terminalCreated: InsideHerdr,
            configureServices: services => services.AddTransient<IExecutableResolver, FindsCodeNinja>());

        // New: the turn creates the session file, and the next prompt waits until a report names the session.
        var created = await Run(["-w", "feat"], "hello", "/exit");
        Assert.True(created.ExitCode == 0, created.Stderr);
        string id = SessionFiles.IdOf(SessionFiles.Single(SessionFolder(WorktreePath("feat"))));
        Assert.True(Reported($"|--agent-session-id|{id}|--|codeninja|-w|feat|--resume|{id}|"), File.ReadAllText(log));

        File.Delete(log);
        var resumed = await Run(["-w", "feat", "--resume"], "/exit");
        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        Assert.True(Reported($"|--agent-session-id|{id}|--|codeninja|-w|feat|--resume|{id}|"), File.ReadAllText(log));
    }

    /// <summary>Finds <c>codeninja</c> on the PATH, and nothing else.</summary>
    private sealed class FindsCodeNinja : IExecutableResolver
    {
        public string? Resolve(string name) => name == "codeninja" ? Path.Combine(Path.GetTempPath(), name) : null;
    }

    /// <summary>
    /// Typed lines: each one after the first, and a lone one, waits until <paramref name="reported"/> holds, so the report
    /// that names the session has run before the session ends.
    /// </summary>
    private sealed class ReportedReader(Func<bool> reported, string[] lines) : TextReader
    {
        private int _read;

        public override string? ReadLine()
        {
            if (_read >= lines.Length) return null;
            if (_read > 0 || lines.Length == 1)
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!reported() && DateTime.UtcNow < deadline) Thread.Sleep(20);
            }

            return lines[_read++];
        }
    }

    // A file the model writes (a new one, or a tracked one edited without a commit) keeps the worktree and its branch;
    // the main checkout is untouched.
    [Theory]
    [InlineData("new.txt")]
    [InlineData("README.md")]
    public async Task NewWorktree_ModelWritesAFile_KeepsTheWorktreeAndBranch_MainCheckoutUnchanged(string file)
    {
        string path = WorktreePath("feat");

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "-p", "x", "--mode", "edit"],
            m => WriteThenAnswer(m, Path.Combine(path, file)));

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("finished\n", stdout);
        Assert.Contains($"worktree: created {path} on new branch feat\n", stderr);
        Assert.EndsWith($"worktree: kept {path}\n", stderr);
        Assert.Equal("hi\n", File.ReadAllText(Path.Combine(path, file)));
        Assert.Equal(file == "README.md" ? "hello\n" : null,
            File.Exists(Path.Combine(_repo, file)) ? File.ReadAllText(Path.Combine(_repo, file)) : null);
        Assert.Equal("", TestGit.Run(_repo, "status", "--porcelain"));
        Assert.Contains(path, WorktreeList());
        Assert.True(BranchExists("feat"));
        // The lock is gone with the session.
        string gitDir = TestGit.Run(path, "rev-parse", "--path-format=absolute", "--git-dir").Trim();
        Assert.False(File.Exists(Path.Combine(gitDir, "codeninja.lock")));
    }

    // A commit leaves a clean status but moves HEAD: the worktree and its branch are kept.
    [Fact]
    public async Task NewWorktree_CommittedDuringTheSession_IsKept()
    {
        string path = WorktreePath("feat");

        var (exitCode, _, stderr) = await RunAsync(["-w", "feat", "-p", "q"], _ =>
        {
            TestGit.Run(path, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
                "commit", "-q", "--allow-empty", "-m", "during");
            return Answer("ok");
        });

        Assert.True(exitCode == 0, stderr);
        Assert.EndsWith($"worktree: kept {path}\n", stderr);
        Assert.Contains(path, WorktreeList());
        Assert.True(BranchExists("feat"));
    }

    // The chat folder ignores itself, so git status is clean, but a run that posted to its session chat keeps the worktree.
    [Fact]
    public async Task NewWorktree_WithASessionChat_IsKept_SayingWhy()
    {
        string path = WorktreePath("feat");

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "-p", "q"], PostThenAnswer);

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("ok\n", stdout);
        Assert.EndsWith($"worktree: kept {path} (it holds a session chat)\n", stderr);
        Assert.Single(Directory.GetFiles(Path.Combine(path, ".codeninja", "chats"), "*.jsonl"));
        Assert.Equal("", TestGit.Run(path, "status", "--porcelain"));
        Assert.Contains(path, WorktreeList());
    }

    // An empty chat file, what a failed first write leaves, holds no chat: the unchanged worktree is removed.
    [Fact]
    public async Task NewWorktree_WithOnlyAnEmptyChatFile_IsRemoved()
    {
        string path = WorktreePath("feat");

        var (exitCode, _, stderr) = await RunAsync(["-w", "feat", "-p", "q"], _ =>
        {
            string chats = Path.Combine(path, ".codeninja", "chats");
            Directory.CreateDirectory(chats);
            File.WriteAllText(Path.Combine(chats, ".gitignore"), "*\n");
            File.WriteAllText(Path.Combine(chats, "0199f3a2-0000-7000-8000-000000000001.jsonl"), "");
            return Answer("ok");
        });

        Assert.True(exitCode == 0, stderr);
        Assert.EndsWith($"worktree: removed {path} (no changes)\n", stderr);
        Assert.DoesNotContain(path, WorktreeList());
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> PostThenAnswer(IEnumerable<ChatMessage> messages)
    {
        await Task.Yield();
        if (!messages.Any(m => m.Role == ChatRole.Tool))
        {
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new FunctionCallContent("call_p", "ChatPost", new Dictionary<string, object?> { ["text"] = "note" })]
            };
            yield break;
        }
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("ok")] };
    }

    // A cleanup git command that fails keeps the worktree, says why, and leaves the exit code alone.
    [Fact]
    public async Task CleanupGitFailure_KeepsTheWorktreeWithTheReason_ExitCodeUnchanged()
    {
        string path = WorktreePath("feat");

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "-p", "q"], _ =>
        {
            TestGit.Run(_repo, "worktree", "lock", path);
            return Answer("ok");
        });

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("ok\n", stdout);
        Assert.Matches($@"worktree: kept {Regex.Escape(path)} \(fatal: [^\n]*locked[^\n]*\)\n\z", stderr);
        Assert.Contains(path, WorktreeList());
        Assert.True(BranchExists("feat"));
    }

    // While the session runs, it holds the worktree's lock, whether this run created the worktree or reuses it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhileTheSessionRuns_TheWorktreeLockIsHeld(bool reused)
    {
        string path = WorktreePath("feat");
        if (reused) TestGit.Run(_repo, "worktree", "add", "-q", "-b", "feat", path, "HEAD");
        bool? locked = null;

        var (exitCode, _, stderr) = await RunAsync(["-w", "feat", "-p", "q"], _ =>
        {
            string gitDir = TestGit.Run(path, "rev-parse", "--path-format=absolute", "--git-dir").Trim();
            try
            {
                new FileStream(Path.Combine(gitDir, "codeninja.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                    .Dispose();
                locked = false;
            }
            catch (IOException)
            {
                locked = true;
            }

            return Answer("ok");
        });

        Assert.True(exitCode == 0, stderr);
        Assert.True(locked);
    }

    // The branch moved while HEAD went back to the start commit: the worktree goes, the branch stays where it moved to.
    [Fact]
    public async Task BranchMovedButHeadBackAtTheStart_RemovesTheWorktree_KeepsTheBranch()
    {
        string path = WorktreePath("feat");
        string start = TestGit.Run(_repo, "rev-parse", "HEAD").Trim();
        string? moved = null;

        var (exitCode, _, stderr) = await RunAsync(["-w", "feat", "-p", "q"], _ =>
        {
            TestGit.Run(path, "-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false",
                "commit", "-q", "--allow-empty", "-m", "during");
            moved = TestGit.Run(path, "rev-parse", "HEAD").Trim();
            TestGit.Run(path, "checkout", "-q", "--detach", start);
            return Answer("ok");
        });

        Assert.True(exitCode == 0, stderr);
        Assert.Matches($@"worktree: removed {Regex.Escape(path)} \(no changes\); kept branch feat \([^\n]+\)\n\z", stderr);
        Assert.False(Path.Exists(path));
        Assert.Equal(moved, TestGit.Run(_repo, "rev-parse", "refs/heads/feat").Trim());
    }

    // A canceled run still leaves its worktree: unchanged, it is removed with its branch, and the run exits 1.
    [Fact]
    public async Task CanceledRun_Exit1_RemovesTheUnchangedWorktree()
    {
        string path = WorktreePath("feat");
        using var cts = new CancellationTokenSource();

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "-p", "q"], _ => CancelThenWait(cts), cts.Token);

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("worktree:", stdout);
        Assert.EndsWith($"worktree: removed {path} (no changes)\n", stderr);
        Assert.False(Path.Exists(path));
        Assert.False(BranchExists("feat"));
    }

    /// <summary>Presses Ctrl+C (cancels <paramref name="cts"/>) while the model is answering, which never happens.</summary>
    private static async IAsyncEnumerable<ChatResponseUpdate> CancelThenWait(CancellationTokenSource cts)
    {
        await cts.CancelAsync();
        await Task.Delay(Timeout.Infinite, cts.Token);
        yield break;
    }

    // --list-profiles ignores --worktree, even an invalid name: it lists and creates nothing.
    [Theory]
    [InlineData("feat")]
    [InlineData("../x")]
    public async Task ListProfiles_IgnoresTheWorktreeOption(string name)
    {
        var (exitCode, stdout, stderr) = await RunAsync(["--list-profiles", "-w", name]);

        Assert.True(exitCode == 0, stderr);
        Assert.StartsWith("Available model profiles:\n", stdout);
        Assert.Contains("mock", stdout);
        Assert.DoesNotContain("worktree:", stdout + stderr);
        Assert.False(Directory.Exists(Path.Combine(_stateHome, "codeninja", "worktrees")));
    }

    // A second run reuses the kept worktree and resumes its session, and keeps the worktree it did not create.
    [Fact]
    public async Task KeptWorktree_SecondRunWithResume_ReusesItAndResumesTheSession_KeepsIt()
    {
        string path = await KeepWorktreeAsync();
        string session = SessionFiles.Single(SessionFolder(path));
        List<string> seen = [];

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "--resume", "-p", "y"], messages =>
        {
            seen.AddRange(messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text));
            return Answer("resumed");
        });

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("resumed\n", stdout);
        Assert.StartsWith($"worktree: using {path}\n", stderr);
        Assert.EndsWith($"worktree: kept {path}\n", stderr);
        Assert.DoesNotContain("worktree: created", stderr);
        Assert.Contains(seen, text => text.EndsWith("first prompt", StringComparison.Ordinal));
        Assert.Equal(session, SessionFiles.Single(SessionFolder(path)));
        Assert.True(File.Exists(Path.Combine(path, "new.txt")));
        Assert.True(BranchExists("feat"));
    }

    // Started inside the kept worktree without --worktree, CodeNinja finds the same session.
    [Fact]
    public async Task KeptWorktree_RunInsideItWithResume_ResumesTheSameSession()
    {
        string path = await KeepWorktreeAsync();
        string session = SessionFiles.Single(SessionFolder(path));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", path);

        var (exitCode, stdout, stderr) = await RunAsync(["--resume", "-p", "z"], _ => Answer("same session"));

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("same session\n", stdout);
        Assert.DoesNotContain("worktree:", stderr);
        Assert.Equal(session, SessionFiles.Single(SessionFolder(path)));
        // The resumed one-shot runs in ask, so its prompt follows a mode block.
        Assert.Contains(SessionFiles.Transcript(session), m => m.Role == ChatRole.User && m.Text.EndsWith("\nz", StringComparison.Ordinal));
    }

    // An existing branch is checked out in the new worktree, which is removed when unchanged, while the branch stays.
    [Fact]
    public async Task ExistingBranch_CreatesTheWorktreeOnIt_RemovesTheWorktreeButKeepsTheBranch()
    {
        TestGit.Run(_repo, "branch", "fix");
        string commit = TestGit.Run(_repo, "rev-parse", "fix").Trim();
        string path = WorktreePath("fix");

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "fix", "-p", "q"], _ => Answer("ok"));

        Assert.True(exitCode == 0, stderr);
        Assert.Equal("ok\n", stdout);
        Assert.Contains($"worktree: created {path} on branch fix\n", stderr);
        Assert.EndsWith($"worktree: removed {path} (no changes)\n", stderr);
        Assert.False(Path.Exists(path));
        Assert.Equal(commit, TestGit.Run(_repo, "rev-parse", "fix").Trim());
    }

    // A branch checked out in another worktree cannot be checked out again: git's reason, exit 2, nothing created.
    [Fact]
    public async Task ExistingBranch_CheckedOutElsewhere_Exit2WithGitsReason()
    {
        TestGit.Run(_repo, "branch", "fix");
        TestGit.Run(_repo, "worktree", "add", "-q", Path.Combine(_root, "elsewhere"), "fix");

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "fix", "-p", "q"]);

        Assert.Equal(2, exitCode);
        Assert.Equal("", stdout);
        Assert.StartsWith("cannot create worktree 'fix': fatal: ", stderr);
        Assert.Single(stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.False(Path.Exists(WorktreePath("fix")));
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a..b")]
    [InlineData("x.lock")]
    [InlineData(".x")]
    [InlineData("x-")]
    [InlineData("a/b")]
    [InlineData("")]
    public async Task InvalidName_Exit2_NothingCreated(string name)
    {
        var (exitCode, stdout, stderr) = await RunAsync(["-w", name, "-p", "q"]);

        Assert.Equal(2, exitCode);
        Assert.Equal("", stdout);
        Assert.Equal($"invalid worktree name '{name}': use 1-64 letters, digits, '.', '_' or '-', starting and ending with a letter or digit\n",
            stderr);
        Assert.False(Directory.Exists(Path.Combine(_stateHome, "codeninja", "worktrees")));
        Assert.Equal([_repo], WorktreeList());
    }

    [Fact]
    public async Task NameRule_AllowsUpTo64Characters_WithDotsUnderscoresAndDashesInside()
    {
        Assert.True(WorktreeSession.IsValidName("a"));
        Assert.True(WorktreeSession.IsValidName("feat_1.2-x"));
        Assert.True(WorktreeSession.IsValidName(new string('a', 64)));
        Assert.False(WorktreeSession.IsValidName(new string('a', 65)));
        Assert.False(WorktreeSession.IsValidName("x\n"));

        // A pure check runs before the worktree is entered: nothing is created for a bad --mode either.
        var (exitCode, _, stderr) = await RunAsync(["-w", "feat", "-p", "q", "--mode", "bogus"]);
        Assert.Equal(2, exitCode);
        Assert.DoesNotContain("worktree:", stderr);
        Assert.False(Path.Exists(WorktreePath("feat")));
    }

    [Fact]
    public async Task NotInARepository_Exit2()
    {
        string plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", plain);

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "-p", "q"]);

        Assert.Equal(2, exitCode);
        Assert.Equal("", stdout);
        Assert.Equal("--worktree needs a git repository\n", stderr);
    }

    // A session error after the worktree was entered still leaves it: the new worktree and branch are removed.
    [Fact]
    public async Task SessionErrorAfterEnter_UnknownProfile_Exit2_RemovesTheNewWorktree()
    {
        string path = WorktreePath("feat");

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "--profile", "nope", "-p", "q"]);

        Assert.Equal(2, exitCode);
        Assert.Equal("", stdout);
        Assert.Equal($"worktree: created {path} on new branch feat\n"
                     + "Profile 'nope' not found in settings.\n"
                     + $"worktree: removed {path} (no changes)\n", stderr);
        Assert.False(Path.Exists(path));
        Assert.False(BranchExists("feat"));
    }

    // Another session holds the worktree's lock: exit 2, and that worktree and its lock are left as they are.
    [Fact]
    public async Task WorktreeInUse_Exit2_OtherSessionUntouched()
    {
        string path = WorktreePath("feat");
        TestGit.Run(_repo, "worktree", "add", "-q", "-b", "feat", path, "HEAD");
        string gitDir = TestGit.Run(path, "rev-parse", "--path-format=absolute", "--git-dir").Trim();
        string lockPath = Path.Combine(gitDir, "codeninja.lock");

        await using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "-p", "q"]);

            Assert.Equal(2, exitCode);
            Assert.Equal("", stdout);
            Assert.Equal("cannot use worktree 'feat': another CodeNinja session is using it\n", stderr);
            Assert.True(File.Exists(lockPath));
        }

        Assert.Contains(path, WorktreeList());
        Assert.True(BranchExists("feat"));
    }

    // The managed folder exists but is not a worktree of this repository (no .git file, or another repository's).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedFolderNotAWorktreeOfThisRepository_Exit2(bool otherRepository)
    {
        string path = WorktreePath("feat");
        if (otherRepository)
        {
            string other = Path.Combine(_root, "other");
            Directory.CreateDirectory(other);
            TestGit.Run(other, "init", "-q");
            File.WriteAllText(Path.Combine(other, "a.txt"), "a\n");
            TestGit.Commit(other);
            TestGit.Run(other, "worktree", "add", "-q", "-b", "feat", path, "HEAD");
        }
        else
        {
            Directory.CreateDirectory(path);
        }

        var (exitCode, stdout, stderr) = await RunAsync(["-w", "feat", "-p", "q"]);

        Assert.Equal(2, exitCode);
        Assert.Equal("", stdout);
        Assert.Equal($"cannot use worktree 'feat': {path} is not a worktree of this repository\n", stderr);
        Assert.True(Directory.Exists(path));
        Assert.False(BranchExists("feat"));
    }
}
