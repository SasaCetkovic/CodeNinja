using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR22 through the REPL, with real git in temporary repositories: <c>/diff</c> against the session baseline, kept
/// across <c>/resume</c>, and never in a request or the session file (NFR18).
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

    public void Dispose() => TestGit.DeleteTempTree(_root);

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
        FakeChatSse.Text(text);

    internal static string ToolCall(string id, string name, object arguments) =>
        FakeChatSse.ToolCall(name, arguments, id, finishReason: "tool_calls");

    private static Settings CreateSettings() => new(
        DefaultProfile: "p",
        Profiles: [
            new Profile("p", Model: "m", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm")
        ],
        Tools: new ToolSettings(MaxIterations: 10),
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(Func<Profile, IChatClient> clients, TextReader input, TextWriter? stdout = null)
    {
        var settings = CreateSettings();
        var terminal = new ConsoleTerminal(input, stdout ?? _stdout, _stderr, width: 200);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"), terminal, new ReplOptions { ClientFactory = clients, SessionFolder = Sessions,
            ProfileName = "p", InitialMode = AgentMode.Edit,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });
    }

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, TextReader input, TextWriter? stdout = null) =>
        await CreateReplAsync(p => new ChatCompletionsClient(new HttpClient(handler), p), input, stdout);

    internal static string[] Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n')
            .Select(Prompts.StripOne).ToArray();

    private static string[] DiffHeaders(IEnumerable<string> lines) =>
        lines.Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)).ToArray();

    private void WriteFile(string relative, string text)
    {
        string path = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void InitRepository()
    {
        TestGit.Run(Project, "init", "-q");
        WriteFile(".gitignore", "ign/\n");
        WriteFile("a.txt", "one\ntwo\nthree\n");
        WriteFile("b.txt", "b\n");
        WriteFile("old.txt", "old\n");
        TestGit.Commit(Project);
    }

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

        // Read through the owner while its Windows lock excludes other processes.
        Repl active = null!;
        string TranscriptHash()
        {
            var history = active.ReadTurns();
            return history.Fingerprint(history.SourceLength);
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
                sessionFile = SessionFiles.Single(Sessions);
                fileBefore = TranscriptHash();
            },
            "/diff",
            () =>
            {
                after = _stdout.ToString().Length;
                fileAfter = TranscriptHash();
            },
            "three", "/exit");
        await using var repl = await CreateReplAsync(Clients, input);
        active = repl;
        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal("from the child\n", File.ReadAllText(Path.Combine(Project, "c.txt")));
        Assert.Equal(6, parent.Bodies.Count);
        string output = _stdout.ToString()[before..after];
        Assert.True(Prompts.EndsWithPrompt(output), output);
        return new Scenario(parent, Prompts.TrimEndPrompt(output), fileBefore, fileAfter, sessionFile);
    }

    [Fact]
    public async Task DiffShowsEveryChangeOfTurnsAChildAndTheUserButNoIgnoredFile_AndNeverReachesTheModelOrTheSessionFile()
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

        Assert.Equal(scenario.FileBeforeDiff, scenario.FileAfterDiff);
        string[] shown = ["diff --git", "deleted file mode", "+++ b/", "--- a/", "+changed outside"];
        // The third turn's request carries the whole transcript the model sees.
        string request = JsonDecoded(scenario.Parent.Bodies[^1]);
        Assert.All(shown, text => Assert.DoesNotContain(text, request));
        Assert.All(shown, text => Assert.DoesNotContain(text, JsonDecoded(File.ReadAllText(scenario.SessionFile))));
        Assert.DoesNotContain("/diff", request);
        Assert.Single(SessionFiles.Events(scenario.SessionFile, "baseline"));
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

    [Fact]
    public async Task SlashResumeKeepsTheOriginalBaseline()
    {
        InitRepository();
        var first = new ScriptedHandler(
            [ToolCall("e1", "Edit", new { file_path = Path.Combine(Project, "a.txt"), old_string = "one", new_string = "ONE" })],
            [Content("done")]);
        await using (var repl = await CreateReplAsync(first, new StringReader("edit it\n/exit\n"), new StringWriter()))
        {
            Assert.Equal(0, await repl.RunAsync());
        }
        Assert.Equal("ONE\ntwo\nthree\n", File.ReadAllText(Path.Combine(Project, "a.txt")));
        string id = SessionFiles.IdOf(SessionFiles.Single(Sessions));

        // The new session's own baseline already holds the edit; after /resume the original one is used.
        int beforeResume = 0, afterResume = 0;
        var input = new ScriptedInput("/diff", () => { beforeResume = _stdout.ToString().Length; }, $"/resume {id}",
            () => { afterResume = _stdout.ToString().Length; }, "/diff", "/exit");
        await using (var second = await CreateReplAsync(new ScriptedHandler(), input))
        {
            Assert.Equal(0, await second.RunAsync());
        }

        Assert.Empty(DiffHeaders(Lines(_stdout.ToString()[..beforeResume])));
        var resumed = Lines(_stdout.ToString()[afterResume..]);
        Assert.Equal(["diff --git a/a.txt b/a.txt"], DiffHeaders(resumed));
        Assert.Contains("-one", resumed);
        Assert.Contains("+ONE", resumed);
        Assert.Single(SessionFiles.Events(SessionStore.PathFor(Sessions, id), "baseline"));
    }
}

/// <summary>
/// <c>/diff</c> through <see cref="Program.Main"/>: a session that edits a file, then <c>--resume</c> and <c>/diff</c>;
/// and a repository with a caching textconv driver, whose <c>.git</c> directory (refs, reflogs, objects and every
/// other file) a session with <c>/diff</c> leaves alone (DW-165).
/// </summary>
[Collection("SequentialCli")]
public sealed class ProgramDiffTests : IDisposable
{
    // A Git project uses its physical path, including when the temp directory is a link (macOS).
    private readonly string _root = ProjectTrust.Canonical(Directory.CreateTempSubdirectory("cn-diff-cli-").FullName);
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
            "providers": {
                "t": {"endpoint": "https://t.example.com", "apiKey": "k"}
            },
            "profiles": [
                {"name": "t", "type": "main", "provider": "t", "model": "tm"}
            ]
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
        TestGit.DeleteTempTree(_root);
    }

    [Fact]
    public Task DiffAfterResumeStillShowsTheFirstSessionsEdit() => AssertDiffAfterResumeAsync(StateHome);

    [Fact]
    public Task DiffWithLongObjectPathsDoesNotSilentlyLoseEdits()
    {
        // Git for Windows must discover the object directory before it honors core.longpaths.
        // Target 230 characters for that directory, but over MAX_PATH for its loose objects.
        string store = Path.Combine(SessionPaths.GetSessionFolder(_projectRoot, _root), "baseline-objects");
        int padding = Math.Max(1, 230 - store.Length - 1);
        return AssertDiffAfterResumeAsync(Path.Combine(_root, new string('s', padding)));
    }

    private async Task AssertDiffAfterResumeAsync(string stateHome)
    {
        string file = Path.Combine(_projectRoot, "a.txt");
        var handler = new ReplDiffTests.ScriptedHandler(
            [ReplDiffTests.ToolCall("e1", "Edit", new { file_path = file, old_string = "one", new_string = "ONE" })],
            [ReplDiffTests.Content("done")]);
        var first = await ProgramHarness.RunAsync(["--mode", "edit"], ["edit it", "/diff", "/exit"],
            profile => new ChatCompletionsClient(new HttpClient(handler), profile), stateHome: stateHome);
        Assert.True(first.ExitCode == 0, first.Stderr);
        Assert.Equal("ONE\n", File.ReadAllText(file));
        Assert.Contains("+ONE", ReplDiffTests.Lines(first.Stdout));

        var resumed = await ProgramHarness.RunAsync(["--resume"], ["/diff", "/exit"],
            profile => new ChatCompletionsClient(new HttpClient(new ReplDiffTests.ScriptedHandler()), profile),
            stateHome: stateHome);

        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        var lines = ReplDiffTests.Lines(resumed.Stdout);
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
        var gitDirectory = TestGit.Fingerprint(_projectRoot);

        string file = Path.Combine(_projectRoot, "a.txt");
        var handler = new ReplDiffTests.ScriptedHandler(
            [ReplDiffTests.ToolCall("e1", "Edit", new { file_path = file, old_string = "one", new_string = "ONE" })],
            [ReplDiffTests.Content("done")]);
        var run = await ProgramHarness.RunAsync(["--mode", "edit"], ["edit it", "/diff", "/exit"],
            profile => new ChatCompletionsClient(new HttpClient(handler), profile), stateHome: StateHome);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("ONE\n", File.ReadAllText(file));
        var lines = ReplDiffTests.Lines(run.Stdout);
        Assert.Contains("diff --git a/a.txt b/a.txt", lines);
        Assert.Contains("-one", lines);
        Assert.Contains("+ONE", lines);
        Assert.DoesNotContain(lines, line => line.Contains("tc:", StringComparison.Ordinal));
        Assert.Equal(refs, TestGit.Refs(_projectRoot));
        Assert.Equal(reflogs, TestGit.Reflogs(_projectRoot));
        Assert.Equal(objects, TestGit.Objects(_projectRoot));
        Assert.Equal(gitDirectory, TestGit.Fingerprint(_projectRoot));

        // The driver and its cache are live: a plain git diff runs the driver and writes the notes ref.
        Assert.Contains("+tc:ONE", TestGit.Run(_projectRoot, "diff", "--no-color", "--no-ext-diff").Split('\n'));
        Assert.Contains(TestGit.Refs(_projectRoot), line => line.StartsWith("refs/notes/textconv/tc ", StringComparison.Ordinal));
    }
}
