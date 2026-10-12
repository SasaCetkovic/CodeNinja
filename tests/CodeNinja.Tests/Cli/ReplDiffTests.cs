using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR22 through the REPL, with real git in temporary repositories: the session baseline and <c>/diff</c>, never in the
/// transcript or the session file (NFR18).
/// </summary>
public sealed class ReplDiffTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-diff-repl-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplDiffTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    internal sealed class ScriptedHandler(params string[][] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int index;
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Bodies)
            {
                Bodies.Add(body);
                index = Bodies.Count - 1;
            }
            var chunks = index < responses.Length ? responses[index] : [Content("extra")];
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>Typed input: each string is a line; each action runs when the REPL asks for the next line.</summary>
    private sealed class ScriptedInput(params object[] items) : TextReader
    {
        private readonly Queue<object> _items = new(items);

        public override string? ReadLine()
        {
            while (_items.TryDequeue(out var item))
            {
                if (item is Action action) action();
                else return (string)item;
            }
            return null;
        }
    }

    internal static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

    internal static string ToolCall(string id, string name, object arguments) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private static Settings CreateSettings(HookSettings? hooks = null) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm")
        },
        Tools: new ToolSettings(MaxIterations: 10),
        Hooks: hooks,
        Jev: new JevSettings(ApiKey: ""));

    /// <remarks>Hooks run for real, as <c>bash -c</c> in the project root.</remarks>
    private async Task<Repl> CreateReplAsync(Func<Profile, IChatClient> clients, TextReader input, AgentMode mode = AgentMode.Edit,
        bool deferRepoMap = false, TextWriter? stdout = null, TextWriter? stderr = null, HookSettings? hooks = null)
    {
        var settings = CreateSettings(hooks);
        var terminal = new ConsoleTerminal(input, stdout ?? _stdout, stderr ?? _stderr, width: 200);
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], terminal, new ReplOptions { ClientFactory = clients, SessionFolder = Sessions,
            ProfileName = "p", InitialMode = mode, DeferRepoMap = deferRepoMap,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });
    }

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, TextReader input, AgentMode mode = AgentMode.Edit,
        bool deferRepoMap = false, TextWriter? stdout = null, TextWriter? stderr = null, HookSettings? hooks = null) =>
        await CreateReplAsync(p => new ChatCompletionsClient(new HttpClient(handler), p), input, mode, deferRepoMap, stdout, stderr, hooks);

    private static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n')
            .Select(Prompts.StripOne).ToArray();

    // The non-empty stderr lines other than the one context meter line each successful prompt prints (FR26).
    private static string[] WithoutContextMeter(string stderr)
    {
        var lines = Lines(stderr).Where(line => line.Length > 0).ToList();
        Assert.Single(lines, line => line.StartsWith("context ", StringComparison.Ordinal));
        return lines.Where(line => !line.StartsWith("context ", StringComparison.Ordinal)).ToArray();
    }

    private static string[] DiffHeaders(IEnumerable<string> lines) =>
        lines.Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)).ToArray();

    private string WriteFile(string relative, string text)
    {
        string path = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private void InitRepository(bool commit = true)
    {
        TestGit.Run(Project, "init", "-q");
        WriteFile(".gitignore", "ign/\n");
        WriteFile("a.txt", "one\ntwo\nthree\n");
        WriteFile("b.txt", "b\n");
        WriteFile("old.txt", "old\n");
        if (commit) TestGit.Commit(Project);
    }

    private static List<JsonDocument> FileLines(string path) =>
        LockedFile.Read(path).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line)).ToList();

    /// <summary>The <c>baseline</c> events of a session file, as their <c>tree</c> values.</summary>
    private static List<string?> BaselineEvents(string path) =>
        FileLines(path).Select(doc => doc.RootElement)
            .Where(e => e.GetProperty("t").GetString() == "event" && e.GetProperty("kind").GetString() == "baseline")
            .Select(e => e.GetProperty("tree").GetString()).ToList();

    private sealed record Scenario(ScriptedHandler Parent, string DiffOutput, string FileBeforeDiff, string FileAfterDiff,
        string SessionFile);

    /// <summary>
    /// Turn 1 writes <c>new.txt</c>; turn 2 edits <c>a.txt</c> and a child <c>Agent</c> writes <c>c.txt</c>; then the
    /// user edits <c>b.txt</c>, deletes <c>old.txt</c> and adds the ignored <c>ign/x</c>, types <c>/diff</c>, and runs a
    /// third turn.
    /// </summary>
    private async Task<Scenario> RunMultiTurnScenarioAsync()
    {
        InitRepository();
        var parent = new ScriptedHandler(
            [ToolCall("w1", "Write", new { file_path = Path.Combine(Project, "new.txt"), content = "brand new\n" })],
            [Content("wrote it")],
            [ToolCall("e1", "Edit", new { file_path = Path.Combine(Project, "a.txt"), old_string = "two", new_string = "TWO" })],
            [ToolCall("s1", "Agent", new { description = "write c", prompt = "write c.txt", writeScope = new[] { "c.txt" } })],
            [Content("edited")],
            [Content("fine")]);
        var child = new ScriptedHandler(
            [ToolCall("cw", "Write", new { file_path = Path.Combine(Project, "c.txt"), content = "from the child\n" })],
            [Content("child done")]);
        var handlers = new Queue<ScriptedHandler>([parent, child]);
        IChatClient Clients(Profile profile)
        {
            lock (handlers) return new ChatCompletionsClient(new HttpClient(handlers.Dequeue()), profile);
        }

        int before = 0, after = 0;
        string fileBefore = "", fileAfter = "", sessionFile = "";
        var input = new ScriptedInput("one", "two",
            () =>
            {
                File.WriteAllText(Path.Combine(Project, "b.txt"), "changed outside\n");
                File.Delete(Path.Combine(Project, "old.txt"));
                WriteFile(Path.Combine("ign", "x"), "ignored\n");
                before = _stdout.ToString().Length;
                fileBefore = LockedFile.Read(sessionFile);
            },
            "/diff",
            () =>
            {
                after = _stdout.ToString().Length;
                fileAfter = LockedFile.Read(sessionFile);
            },
            "three", "/exit");
        await using var repl = await CreateReplAsync(Clients, input);
        sessionFile = repl.SessionFilePath;

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal("from the child\n", File.ReadAllText(Path.Combine(Project, "c.txt")));
        Assert.Equal(6, parent.Bodies.Count);
        string output = _stdout.ToString()[before..after];
        Assert.True(Prompts.EndsWithPrompt(output), output);
        return new Scenario(parent, Prompts.TrimEndPrompt(output), fileBefore, fileAfter, sessionFile);
    }

    [Fact]
    public async Task NewSessionRecordsTheStartTimeWorkingTreeRightAfterTheHeaderOnTheFirstWrite()
    {
        InitRepository();
        WriteFile("untracked.txt", "u\n");
        WriteFile(Path.Combine("ign", "x"), "ignored\n");
        var handler = new ScriptedHandler([Content("hello")]);
        await using var repl = await CreateReplAsync(handler, new StringReader("hi\n/exit\n"), AgentMode.Ask);
        Assert.False(File.Exists(repl.SessionFilePath));
        // Later changes are not part of the baseline.
        WriteFile("later.txt", "l\n");

        Assert.Equal(0, await repl.RunAsync());

        var lines = FileLines(repl.SessionFilePath);
        Assert.Equal("header", lines[0].RootElement.GetProperty("t").GetString());
        var baseline = lines[1].RootElement;
        Assert.Equal("event", baseline.GetProperty("t").GetString());
        Assert.Equal("baseline", baseline.GetProperty("kind").GetString());
        string tree = baseline.GetProperty("tree").GetString()!;
        Assert.True(WorkingTreeSnapshots.IsTreeId(tree), tree);
        Assert.Single(BaselineEvents(repl.SessionFilePath));
        Assert.Equal([".gitignore", "a.txt", "b.txt", "old.txt", "untracked.txt"],
            TestGit.LsTree(Project, Sessions, tree).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Matches("^context [^\r\n]*\r?\n\\z", _stderr.ToString());
    }

    [Fact]
    public async Task DiffShowsEveryChangeOfSeveralTurnsAChildAndTheUserButNoIgnoredFile()
    {
        var scenario = await RunMultiTurnScenarioAsync();

        var lines = Lines(scenario.DiffOutput);
        Assert.Equal(
            ["diff --git a/a.txt b/a.txt", "diff --git a/b.txt b/b.txt", "diff --git a/c.txt b/c.txt",
             "diff --git a/new.txt b/new.txt", "diff --git a/old.txt b/old.txt"],
            DiffHeaders(lines));
        Assert.Equal("diff --git a/a.txt b/a.txt", lines[0]);
        Assert.Contains("-two", lines);
        Assert.Contains("+TWO", lines);
        Assert.Contains("+changed outside", lines);
        Assert.Contains("+from the child", lines);
        Assert.Contains("+brand new", lines);
        Assert.Contains("deleted file mode 100644", lines);
        Assert.DoesNotContain(lines, line => line.Contains("ign/x", StringComparison.Ordinal));
        Assert.DoesNotContain("cannot show diff", _stderr.ToString());
    }

    [Fact]
    public async Task DiffOutputNeverReachesTheModelOrTheSessionFile()
    {
        var scenario = await RunMultiTurnScenarioAsync();

        Assert.Equal(scenario.FileBeforeDiff, scenario.FileAfterDiff);
        string[] shown = ["diff --git", "deleted file mode", "+++ b/", "--- a/", "+changed outside", "No changes since"];
        // The third turn's request carries the whole transcript the model sees.
        string request = JsonDecoded(scenario.Parent.Bodies[^1]);
        Assert.All(shown, text => Assert.DoesNotContain(text, request));
        Assert.All(shown, text => Assert.DoesNotContain(text, JsonDecoded(File.ReadAllText(scenario.SessionFile))));
        Assert.DoesNotContain("/diff", request);
        Assert.Single(BaselineEvents(scenario.SessionFile));
    }

    /// <summary>The text of every JSON string in each line of <paramref name="jsonLines"/>, so escapes cannot hide a match.</summary>
    private static string JsonDecoded(string jsonLines)
    {
        var builder = new StringBuilder();
        void Walk(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String: builder.Append(element.GetString()).Append((char)1); break;
                case JsonValueKind.Object: foreach (var p in element.EnumerateObject()) Walk(p.Value); break;
                case JsonValueKind.Array: foreach (var item in element.EnumerateArray()) Walk(item); break;
            }
        }
        foreach (string line in jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var doc = JsonDocument.Parse(line);
            Walk(doc.RootElement);
        }
        return builder.ToString();
    }

    /// <summary>The <c>tool</c> messages of a request body, by call id.</summary>
    private static Dictionary<string, string> ToolResults(string body)
    {
        using var request = JsonDocument.Parse(body);
        return request.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "tool")
            .ToDictionary(m => m.GetProperty("tool_call_id").GetString()!, m => m.GetProperty("content").GetString()!);
    }

    // DW-169: the live diff shows the tool's own change, read before PostToolUse runs; /diff shows the working tree as a
    // PostToolUse hook rewrote it.
    [Fact]
    public async Task LiveDiffShowsTheToolsOwnChangeAndDiffShowsWhatAPostToolUseHookWrote()
    {
        InitRepository();
        string a = Path.Combine(Project, "a.txt");
        string created = Path.Combine(Project, "new.txt");
        var hooks = new HookSettings(PostToolUse:
        [
            new("Edit", [new(Command: "printf 'formatted\\n' >> a.txt")]),
            new("Write", [new(Command: "printf 'formatted\\n' >> new.txt")])
        ]);
        var handler = new ScriptedHandler(
            [ToolCall("e1", "Edit", new { file_path = a, old_string = "two", new_string = "TWO" })],
            [ToolCall("w1", "Write", new { file_path = created, content = "brand new\n" })],
            [Content("done")]);
        int before = 0, after = 0;
        var input = new ScriptedInput("go", () => { before = _stdout.ToString().Length; }, "/diff",
            () => { after = _stdout.ToString().Length; }, "/exit");
        await using var repl = await CreateReplAsync(handler, input, hooks: hooks);

        Assert.Equal(0, await repl.RunAsync());

        string live = _stdout.ToString()[..before];
        Assert.Equal(
            ["Edit a.txt", "  @@ -1,3 +1,3 @@", "   one", "  -two", "  +TWO", "   three",
             "Write new.txt", "  @@ -0,0 +1 @@", "  +brand new"],
            Lines(live).Where(line => Regex.IsMatch(line, "^(Edit|Write) |^  ")));
        Assert.DoesNotContain("formatted", live);

        var diff = Lines(_stdout.ToString()[before..after]);
        Assert.Equal(["diff --git a/a.txt b/a.txt", "diff --git a/new.txt b/new.txt"], DiffHeaders(diff));
        Assert.Contains("+TWO", diff);
        Assert.Contains("+brand new", diff);
        Assert.Equal(2, diff.Count(line => line == "+formatted"));

        Assert.Equal("one\nTWO\nthree\nformatted\n", File.ReadAllText(a));
        Assert.Equal("brand new\nformatted\n", File.ReadAllText(created));
        Assert.Equal($"The file {a} has been updated (1 replacement).", ToolResults(handler.Bodies[1])["e1"]);
        Assert.Equal($"File created successfully at: {created}", ToolResults(handler.Bodies[2])["w1"]);
    }

    /// <summary>The first session edits <c>a.txt</c> with a turn and exits; its id is returned.</summary>
    private async Task<string> RunEditingSessionAsync()
    {
        var handler = new ScriptedHandler(
            [ToolCall("e1", "Edit", new { file_path = Path.Combine(Project, "a.txt"), old_string = "one", new_string = "ONE" })],
            [Content("done")]);
        await using var first = await CreateReplAsync(handler, new StringReader("edit it\n/exit\n"), stdout: new StringWriter());
        Assert.Equal(0, await first.RunAsync());
        Assert.Equal("ONE\ntwo\nthree\n", File.ReadAllText(Path.Combine(Project, "a.txt")));
        return first.Session.SessionId;
    }

    [Fact]
    public async Task SlashResumeKeepsTheOriginalBaseline()
    {
        InitRepository();
        string id = await RunEditingSessionAsync();

        // The new session's own baseline already holds the edit; after /resume the original one is used.
        await using var second = await CreateReplAsync(new ScriptedHandler(), new StringReader($"/diff\n/resume {id}\n/diff\n/exit\n"));
        Assert.Equal(0, await second.RunAsync());

        var lines = Lines(_stdout.ToString());
        int resumed = Array.FindIndex(lines, line => line.StartsWith("Resumed session ", StringComparison.Ordinal));
        Assert.True(resumed > 0, _stdout.ToString());
        Assert.Contains("No changes since the session started.", lines[..resumed]);
        Assert.Equal(["diff --git a/a.txt b/a.txt"], DiffHeaders(lines[resumed..]));
        Assert.Contains("-one", lines[resumed..]);
        Assert.Contains("+ONE", lines[resumed..]);
        Assert.Single(BaselineEvents(SessionStore.PathFor(Sessions, id)));
    }

    [Fact]
    public async Task ResumePlaceholderCapturesNothingAndTheResumedSessionDiffsAgainstItsBaseline()
    {
        InitRepository();
        string id = await RunEditingSessionAsync();
        string later = WriteFile("later.txt", "later\n");
        string laterBlob = TestGit.Run(Project, "hash-object", later).Trim();

        // As --resume does: a placeholder REPL (deferRepoMap) adopts the session before the REPL runs.
        await using var placeholder = await CreateReplAsync(new ScriptedHandler(), new StringReader("/diff\n/exit\n"), deferRepoMap: true);
        Assert.False(TestGit.StoreHas(Sessions, laterBlob));
        Assert.True(await placeholder.ResumeAsync(id, profileOverride: null));
        Assert.False(TestGit.StoreHas(Sessions, laterBlob));
        Assert.Equal(0, await placeholder.RunAsync());

        var lines = Lines(_stdout.ToString());
        Assert.Equal(["diff --git a/a.txt b/a.txt", "diff --git a/later.txt b/later.txt"], DiffHeaders(lines));
        Assert.Contains("+ONE", lines);
        Assert.Contains("+later", lines);
        Assert.Single(BaselineEvents(SessionStore.PathFor(Sessions, id)));
    }

    [Fact]
    public async Task ResumePlaceholderWithoutAResumeHasNoBaseline()
    {
        InitRepository();
        await using var placeholder = await CreateReplAsync(new ScriptedHandler(), new StringReader("/diff\n/exit\n"), deferRepoMap: true);
        Assert.Equal(0, await placeholder.RunAsync());
        Assert.Contains("No baseline was recorded for this session.", Lines(_stdout.ToString()));
    }

    [Fact]
    public async Task NoChangeRightAfterStartSaysSoInOneLine()
    {
        InitRepository();
        WriteFile("untracked.txt", "u\n");
        await using var repl = await CreateReplAsync(new ScriptedHandler(), new StringReader("/diff\n/exit\n"));
        Assert.Equal(0, await repl.RunAsync());

        var lines = Lines(_stdout.ToString());
        Assert.Equal("No changes since the session started.", lines[1]);
        Assert.Equal([""], lines[2..]);
        Assert.Equal("", _stderr.ToString());
    }

    [Fact]
    public async Task OutsideGitDiffSaysSoAndNoBaselineIsRecorded()
    {
        WriteFile("a.txt", "a\n");
        var handler = new ScriptedHandler([Content("hello")]);
        await using var repl = await CreateReplAsync(handler, new StringReader("hi\n/diff\n/exit\n"), AgentMode.Ask);
        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("Not a git repository.", Lines(_stdout.ToString()));
        Assert.Empty(BaselineEvents(repl.SessionFilePath));
        Assert.Matches("^context [^\r\n]*\r?\n\\z", _stderr.ToString());
        Assert.False(Directory.Exists(WorkingTreeSnapshots.ObjectStorePath(Sessions)));
    }

    [Fact]
    public async Task LegacySessionWithoutABaselineSaysSoAfterResume()
    {
        InitRepository();
        string id = Guid.CreateVersion7().ToString();
        using (var store = SessionStore.Create(Sessions, id,
            () => new SessionHeader(id, Project, "p", PrefixHashes.Compute([], "", ""))))
        {
            store.AppendUnit(new UserExchangeUnit(new ChatMessage(ChatRole.User, "hi")));
        }

        await using var repl = await CreateReplAsync(new ScriptedHandler(), new StringReader($"/resume {id}\n/diff\n/exit\n"));
        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("No baseline was recorded for this session.", Lines(_stdout.ToString()));
        Assert.Empty(BaselineEvents(SessionStore.PathFor(Sessions, id)));
    }

    [Fact]
    public async Task FreshRepositoryWithoutCommitsOrIndexRecordsABaselineAndNewFilesDiffAsAdded()
    {
        InitRepository(commit: false);
        Assert.False(File.Exists(Path.Combine(Project, ".git", "index")));
        var handler = new ScriptedHandler(
            [ToolCall("w1", "Write", new { file_path = Path.Combine(Project, "new.txt"), content = "n\n" })],
            [Content("ok")]);
        await using var repl = await CreateReplAsync(handler, new StringReader("go\n/diff\n/exit\n"));
        Assert.Equal(0, await repl.RunAsync());

        var lines = Lines(_stdout.ToString());
        Assert.Equal(["diff --git a/new.txt b/new.txt"], DiffHeaders(lines));
        Assert.Contains("new file mode 100644", lines);
        Assert.Contains("+n", lines);
        string tree = Assert.Single(BaselineEvents(repl.SessionFilePath))!;
        Assert.Contains("a.txt", TestGit.LsTree(Project, Sessions, tree));
        Assert.False(File.Exists(Path.Combine(Project, ".git", "index")));
    }

    [Fact]
    public async Task LostObjectStoreFailsOnStderrWithGitsFirstLine()
    {
        InitRepository();
        // An untracked file keeps the baseline tree out of the repository's own objects.
        WriteFile("untracked.txt", "u\n");
        var input = new ScriptedInput(
            () =>
            {
                Directory.Delete(WorkingTreeSnapshots.ObjectStorePath(Sessions), recursive: true);
                WriteFile("a.txt", "changed\n");
            },
            "/diff", "/exit");
        await using var repl = await CreateReplAsync(new ScriptedHandler(), input);
        Assert.Equal(0, await repl.RunAsync());

        string error = Assert.Single(Lines(_stderr.ToString()), line => line.Length > 0);
        Assert.StartsWith("cannot show diff: fatal: ", error);
        Assert.DoesNotContain(Lines(_stdout.ToString()), line => line.StartsWith("diff --git", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ControlCharactersAreShownAsUnderscoresAndCarriageReturnsDropped()
    {
        InitRepository();
        WriteFile("crlf.txt", "plain\r\n");
        TestGit.Commit(Project);
        var input = new ScriptedInput(new Action(() => WriteFile("crlf.txt", "plain\r\nesc\u001b[31m rlo\u202e x\r\n")), "/diff", "/exit");
        await using var repl = await CreateReplAsync(new ScriptedHandler(), input);
        Assert.Equal(0, await repl.RunAsync());

        string stdout = _stdout.ToString();
        var lines = Lines(stdout);
        Assert.Contains(" plain", lines);
        Assert.Contains("+esc_[31m rlo_ x", lines);
        Assert.DoesNotContain('\u001b', stdout);
        Assert.DoesNotContain('\u202e', stdout);
        Assert.DoesNotContain('\r', stdout);
        Assert.DoesNotContain(lines, line => line.EndsWith('_'));
    }

    [Fact]
    public async Task ASessionWithDiffLeavesTheRepositoryGitDirectoryUnchanged()
    {
        InitRepository();
        WriteFile("a.txt", "modified\n");
        WriteFile("untracked.txt", "u\n");
        var before = TestGit.Fingerprint(Project);
        var handler = new ScriptedHandler(
            [ToolCall("w1", "Write", new { file_path = Path.Combine(Project, "new.txt"), content = "n\n" })],
            [Content("ok")]);
        await using (var repl = await CreateReplAsync(handler, new StringReader("go\n/diff\n/exit\n")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Contains("diff --git a/new.txt b/new.txt", Lines(_stdout.ToString()));
        Assert.Equal(before, TestGit.Fingerprint(Project));
    }

    [Theory]
    [InlineData("/diff now")]
    [InlineData("/diff --stat")]
    [InlineData("/DIFF x")]
    public async Task AnyArgumentPrintsUsageAndNothingElse(string command)
    {
        InitRepository();
        WriteFile("a.txt", "changed\n");
        await using var repl = await CreateReplAsync(new ScriptedHandler(), new StringReader(command + "\n/exit\n"));
        Assert.Equal(0, await repl.RunAsync());

        var lines = Lines(_stdout.ToString());
        Assert.Equal(["Usage: /diff", ""], lines[1..]);
        Assert.Equal("", _stderr.ToString());
    }

    [Fact]
    public async Task HelpListsDiff()
    {
        await using var repl = await CreateReplAsync(new ScriptedHandler(), new StringReader("/help\n/exit\n"));
        Assert.Equal(0, await repl.RunAsync());
        Assert.Contains(Lines(_stdout.ToString()), line => line.StartsWith("  /diff ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailedCaptureWarnsOnceAndTheSessionContinuesWithoutABaseline()
    {
        InitRepository();
        // The object store cannot be created where a file is in the way.
        Directory.CreateDirectory(Sessions);
        File.WriteAllText(WorkingTreeSnapshots.ObjectStorePath(Sessions), "in the way");
        var handler = new ScriptedHandler([Content("hello")]);
        await using var repl = await CreateReplAsync(handler, new StringReader("hi\n/diff\n/exit\n"), AgentMode.Ask);
        Assert.Equal(0, await repl.RunAsync());

        string warning = Assert.Single(WithoutContextMeter(_stderr.ToString()));
        Assert.StartsWith("warning: /diff baseline not recorded: ", warning);
        Assert.Contains("No baseline was recorded for this session.", Lines(_stdout.ToString()));
        Assert.Contains("hello", _stdout.ToString());
        Assert.Empty(BaselineEvents(repl.SessionFilePath));
    }
}

/// <summary>
/// <c>/diff</c> through <see cref="Program.Main"/>: a session that edits a file, then <c>--resume</c> and <c>/diff</c>;
/// and a repository with a caching textconv driver, whose refs, reflogs and objects <c>/diff</c> leaves alone (DW-165).
/// </summary>
[Collection("SequentialCli")]
public sealed class ProgramDiffTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-diff-cli-").FullName;
    private readonly string _projectRoot;
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    private string StateHome => Path.Combine(_root, "state");

    public ProgramDiffTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), """
        {
            "defaultProfile": "t",
            "profiles": {
                "t": { "modelId": "tm", "provider": { "endpoint": "https://t.example.com", "apiKey": "k" } }
            }
        }
        """);
        File.WriteAllText(Path.Combine(_projectRoot, "a.txt"), "one\n");
        TestGit.Run(_projectRoot, "init", "-q");
        TestGit.Commit(_projectRoot);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", StateHome);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _originalStateHome);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task DiffAfterResumeStillShowsTheFirstSessionsEdit()
    {
        string file = Path.Combine(_projectRoot, "a.txt");
        var handler = new ReplDiffTests.ScriptedHandler(
            [ReplDiffTests.ToolCall("e1", "Edit", new { file_path = file, old_string = "one", new_string = "ONE" })],
            [ReplDiffTests.Content("done")]);
        var first = await ProgramHarness.RunAsync(["--mode", "edit"], ["edit it", "/diff", "/exit"],
            profile => new ChatCompletionsClient(new HttpClient(handler), profile), stateHome: StateHome);
        Assert.True(first.ExitCode == 0, first.Stderr);
        Assert.Equal("ONE\n", File.ReadAllText(file));
        Assert.Contains("+ONE", first.Stdout.Split('\n'));

        var resumed = await ProgramHarness.RunAsync(["--resume"], ["/diff", "/exit"],
            profile => new ChatCompletionsClient(new HttpClient(new ReplDiffTests.ScriptedHandler()), profile),
            stateHome: StateHome);

        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        var lines = resumed.Stdout.Split('\n').Select(Prompts.StripOne).ToArray();
        Assert.Contains("diff --git a/a.txt b/a.txt", lines);
        Assert.Contains("-one", lines);
        Assert.Contains("+ONE", lines);
        Assert.DoesNotContain("warning:", resumed.Stderr);
    }

    [Fact]
    public async Task DiffRunsNoTextconvDriverAndLeavesRefsReflogsAndObjectsUnchanged()
    {
        // A caching textconv driver set in the repository's own config, since the harness hides the user's. The cache
        // commits its notes, so it also needs an identity there: without one, a diff that runs the driver fails instead
        // of writing the notes ref.
        TestGit.Run(_projectRoot, "config", "user.name", "Test");
        TestGit.Run(_projectRoot, "config", "user.email", "test@example.com");
        TestGit.Run(_projectRoot, "config", "diff.tc.textconv", "sed s/^/tc:/");
        TestGit.Run(_projectRoot, "config", "diff.tc.cachetextconv", "true");
        File.WriteAllText(Path.Combine(_projectRoot, ".gitattributes"), "*.txt diff=tc\n");
        TestGit.Commit(_projectRoot);
        var refs = TestGit.Refs(_projectRoot);
        var reflogs = TestGit.Reflogs(_projectRoot);
        var objects = TestGit.Objects(_projectRoot);

        string file = Path.Combine(_projectRoot, "a.txt");
        var handler = new ReplDiffTests.ScriptedHandler(
            [ReplDiffTests.ToolCall("e1", "Edit", new { file_path = file, old_string = "one", new_string = "ONE" })],
            [ReplDiffTests.Content("done")]);
        var run = await ProgramHarness.RunAsync(["--mode", "edit"], ["edit it", "/diff", "/exit"],
            profile => new ChatCompletionsClient(new HttpClient(handler), profile), stateHome: StateHome);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("ONE\n", File.ReadAllText(file));
        var lines = run.Stdout.Split('\n').Select(Prompts.StripOne).ToArray();
        Assert.Contains("diff --git a/a.txt b/a.txt", lines);
        Assert.Contains("-one", lines);
        Assert.Contains("+ONE", lines);
        Assert.DoesNotContain(lines, line => line.Contains("tc:", StringComparison.Ordinal));
        Assert.Equal(refs, TestGit.Refs(_projectRoot));
        Assert.Equal(reflogs, TestGit.Reflogs(_projectRoot));
        Assert.Equal(objects, TestGit.Objects(_projectRoot));

        // The driver and its cache are live: a plain git diff runs the driver and writes the notes ref.
        Assert.Contains("+tc:ONE", TestGit.Run(_projectRoot, "diff", "--no-color", "--no-ext-diff").Split('\n'));
        Assert.Contains(TestGit.Refs(_projectRoot), line => line.StartsWith("refs/notes/textconv/tc ", StringComparison.Ordinal));
    }
}
