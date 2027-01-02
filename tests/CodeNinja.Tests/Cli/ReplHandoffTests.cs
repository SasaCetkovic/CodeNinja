using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>/handoff</c> through the REPL (FR27): the handoff file, the notes request, the fresh session and the links
/// between the two session files, a declined or canceled handoff, and a fresh session file that cannot be created,
/// with real git in temporary folders.
/// </summary>
public sealed class ReplHandoffTests : IDisposable
{
    private const string Notes = "### Decisions\n- Keep the API.\n\n### Dead ends\n- None.\n\n### Next steps\n- Fix LoginTest.";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-handoff-repl-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Handoffs => Path.Combine(Project, ".agents", "handoffs");

    public ReplHandoffTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Path.Combine(_root, "home"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose() => TestGit.DeleteTempTree(_root);

    /// <summary>Answers each request with the next response.</summary>
    private sealed class ScriptedHandler(params string[][] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public Action<int>? OnRequest { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int index;
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Bodies)
            {
                Bodies.Add(body);
                index = Bodies.Count - 1;
            }
            OnRequest?.Invoke(index);
            cancellationToken.ThrowIfCancellationRequested();
            var chunks = index < responses.Length ? responses[index] : [Content("extra")];
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>Typed input: a string is a line, and an action runs before the next line.</summary>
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

    private sealed class RecordingHooks : IHookProcessExecutor
    {
        public List<JsonElement> Payloads { get; } = [];

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            lock (Payloads) Payloads.Add(JsonDocument.Parse(stdinPayload).RootElement.Clone());
            return Task.FromResult(new HookProcessOutput(0, "{}", "", false, TimeSpan.FromMilliseconds(1)));
        }
    }

    private static string Content(string text) => FakeChatSse.Text(text);

    private static string ToolCall(string id, string name, object arguments) =>
        FakeChatSse.ToolCall(name, arguments, id, finishReason: "tool_calls");

    private async Task<Repl> CreateReplAsync(
        ScriptedHandler handler,
        TextReader input,
        AgentMode mode = AgentMode.Edit,
        HookSettings? hooks = null,
        IHookProcessExecutor? hookExecutor = null,
        Action<ConsoleTerminal>? terminalCreated = null,
        bool restricted = false)
    {
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: [
                new Profile("p", Model: "m", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm")
            ],
            Tools: new ToolSettings(MaxIterations: 10),
            Hooks: hooks,
            Jev: new JevSettings(ApiKey: "")) { Restricted = restricted };
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, width: 200);
        terminalCreated?.Invoke(terminal);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"), terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            InitialMode = mode, HookExecutor = hookExecutor,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });
    }

    /// <summary>Runs before the second prompt: the id of the session the first turn wrote.</summary>
    private Action CaptureSessionId(Action<string> captured) =>
        () => captured(SessionFiles.IdOf(SessionFiles.Single(Sessions)));

    /// <summary>The session file of the folder's other session, besides <paramref name="id"/>.</summary>
    private string OtherSessionFile(string id) =>
        Assert.Single(SessionFiles.All(Sessions), path => SessionFiles.IdOf(path) != id);

    private static List<JsonElement> Messages(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages").EnumerateArray().Select(m => m.Clone()).ToList();
    }

    private static string Text(JsonElement message) =>
        message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? string.Empty
            : string.Empty;

    private static List<string> UserTexts(string body) =>
        Messages(body).Where(m => m.GetProperty("role").GetString() == "user").Select(Text).ToList();

    private string[] HandoffFiles() =>
        Directory.Exists(Handoffs) ? Directory.GetFiles(Handoffs).Order(StringComparer.Ordinal).ToArray() : [];

    private static int CountOf(string text, string value) => Regex.Matches(text, Regex.Escape(value)).Count;

    private static string FirstTurnContext(AgentMode mode) =>
        mode.ContextBlock() + "\n" + Repl.ReviewWorkflowBlock(new ChatPromptTools(CanPost: true, CanRead: true), main: true) + "\n";

    [Fact]
    public async Task HappyPath_WritesTheFile_StartsAFreshSession_AndLinksBothFiles()
    {
        TestGit.Run(Project, "init", "-q");
        Directory.CreateDirectory(Path.Combine(Project, "src"));
        File.WriteAllText(Path.Combine(Project, "src", "a.cs"), "class A { }\n");
        TestGit.Commit(Project);
        var handler = new ScriptedHandler(
            [ToolCall("e1", "Edit", new { file_path = Path.Combine(Project, "src", "a.cs"), old_string = "A", new_string = "B" })],
            [Content("done")],
            [Content(Notes)],
            [Content("continuing")]);
        string oldId = "";
        await using (var repl = await CreateReplAsync(handler,
            new ScriptedInput("Fix login", CaptureSessionId(id => oldId = id), "/handoff", "y", "go on", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        string oldFile = SessionStore.PathFor(Sessions, oldId);
        string newFile = OtherSessionFile(oldId);
        string newId = SessionFiles.IdOf(newFile);
        Assert.True(Guid.TryParse(newId, out var parsed) && parsed.Version == 7);

        // The file names the source session and ends with the model's notes.
        string file = Assert.Single(HandoffFiles());
        string relative = Path.GetRelativePath(Project, file).Replace(Path.DirectorySeparatorChar, '/');
        Assert.Matches(@"^\.agents/handoffs/\d{8}T\d{6}Z-fix-login\.md$", relative);
        string text = File.ReadAllText(file);
        Assert.Contains($"sourceSession: {oldId}\n", text);
        Assert.EndsWith(Notes + "\n", text);
        Assert.Contains(relative, _stdout.ToString());
        Assert.Contains(newId, _stdout.ToString());

        // The notes request: the stable prefix, the history and one more user message, with the tools and
        // tool_choice none.
        Assert.Equal(4, handler.Bodies.Count);
        using (var first = JsonDocument.Parse(handler.Bodies[0]))
        using (var notes = JsonDocument.Parse(handler.Bodies[2]))
        {
            Assert.Equal("none", notes.RootElement.GetProperty("tool_choice").GetString());
            Assert.Equal(first.RootElement.GetProperty("tools").GetRawText(), notes.RootElement.GetProperty("tools").GetRawText());
        }
        Assert.Equal(Text(Messages(handler.Bodies[0])[0]), Text(Messages(handler.Bodies[2])[0]));
        Assert.Equal(6, Messages(handler.Bodies[2]).Count);

        // The fresh session's first request: the prefix and one user message with the mode block, the handoff block
        // and the prompt.
        var fresh = Messages(handler.Bodies[3]);
        Assert.Equal(2, fresh.Count);
        Assert.Equal(Text(Messages(handler.Bodies[0])[0]), Text(fresh[0]));
        Assert.Equal(FirstTurnContext(AgentMode.Edit) + Handoff.ContextBlock(text) + "\ngo on", Text(fresh[1]));

        // The old file holds the history plus the notes request and its answer, then the handoff event; the fresh
        // file has the same event after its header and its own baseline, then only its own turn. No offer or status
        // line reached either transcript.
        var oldLines = SessionFiles.Lines(oldFile);
        Assert.Equal("handoff", oldLines[^1].GetProperty("kind").GetString());
        var oldTranscript = SessionFiles.Transcript(oldFile);
        Assert.Equal(6, oldTranscript.Count);
        Assert.Equal(UserTexts(handler.Bodies[2]).Last(), oldTranscript[^2].Text);
        Assert.Equal(Notes, oldTranscript[^1].Text);
        var newLines = SessionFiles.Lines(newFile);
        Assert.Equal("header", newLines[0].GetProperty("t").GetString());
        Assert.Equal("p", newLines[0].GetProperty("profile").GetString());
        Assert.Equal("baseline", newLines[1].GetProperty("kind").GetString());
        Assert.Equal("handoff", newLines[2].GetProperty("kind").GetString());
        Assert.Equal("mode", newLines[3].GetProperty("kind").GetString());
        Assert.Equal("edit", newLines[3].GetProperty("mode").GetString());
        Assert.Equal(["go on", "continuing"], SessionFiles.Transcript(newFile).Select(m => m.Text.Split('\n')[^1]));
        Assert.NotEqual(SessionFiles.Events(oldFile, "baseline").Single().GetProperty("tree").GetString(),
            newLines[1].GetProperty("tree").GetString());
        foreach (var e in new[] { Assert.Single(SessionFiles.Events(oldFile, "handoff")), newLines[2] })
        {
            Assert.Equal(oldId, e.GetProperty("from").GetString());
            Assert.Equal(newId, e.GetProperty("to").GetString());
            Assert.Equal(relative, e.GetProperty("file").GetString());
        }

        // The notes request is logged as a provider call of the old session.
        Assert.Equal(3, CountOf(File.ReadAllText(Path.Combine(Sessions, oldId + ".log.jsonl")), "\"kind\":\"provider\""));
        Assert.Equal(1, CountOf(File.ReadAllText(Path.Combine(Sessions, newId + ".log.jsonl")), "\"kind\":\"provider\""));
    }

    [Fact]
    public async Task Decline_KeepsTheSession_WithOnlyTheRequestAndNotesAdded_OutsideGit()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("again")]);
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "n", "next", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Single(HandoffFiles());
        string session = SessionFiles.Single(Sessions);
        Assert.Equal(["Fix login", "hello", UserTexts(handler.Bodies[1]).Last(), Notes, "next", "again"],
            SessionFiles.Transcript(session).Select(m => m.Text.Replace(FirstTurnContext(AgentMode.Edit), "")));
        Assert.Empty(SessionFiles.Events(session, "handoff"));
        Assert.Equal(6, Messages(handler.Bodies[2]).Count);
    }

    [Theory]
    [InlineData("n")]
    [InlineData(null)]
    public async Task SkipNotes_DeclineOrEof_WritesOnlyLocalFactsAndKeepsTheSession(string? answer)
    {
        TestGit.Run(Project, "init", "-q");
        string changedFile = Path.Combine(Project, "login.txt");
        File.WriteAllText(changedFile, "before\n");
        TestGit.Commit(Project);
        var handler = new ScriptedHandler([Content("hello")], [Content("will do")]);
        var input = new List<object>
        {
            "Fix login", (Action)(() => File.WriteAllText(changedFile, "after\n")),
            "Keep the API", "/HANDOFF sKiP-nOtEs"
        };
        if (answer != null) input.Add(answer);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput(input.ToArray()));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(2, handler.Bodies.Count);
        string session = SessionFiles.Single(Sessions);
        Assert.Empty(SessionFiles.Events(session, repl, "handoff"));
        Assert.Equal(["Fix login", "hello", "Keep the API", "will do"],
            SessionFiles.Transcript(session, repl).Select(m => m.Text.Replace(FirstTurnContext(AgentMode.Edit), "")));
        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains($"sourceSession: {SessionFiles.IdOf(session)}\n", text);
        Assert.Contains("reviewed: true\n", text);
        Assert.Contains("## Original task\n\nFix login\n\nLatest user instructions:\n\nKeep the API", text);
        Assert.Contains("## Files changed\n\n- M login.txt\n", text);
        Assert.DoesNotContain("review-workflow", text);
        Assert.EndsWith("## Notes\n\nThe model's notes are missing: skipped at your request\n", text);
        Assert.Contains("[Y/e/n]", _stdout.ToString());
    }

    [Fact]
    public async Task SkipNotes_Accept_LinksSessionsAndSendsHandoffOnlyWithTheNextPrompt()
    {
        var handler = new ScriptedHandler([Content("old answer")], [Content("fresh answer")]);
        string oldId = "";
        string handoff = "";
        await using var repl = await CreateReplAsync(handler, new ScriptedInput(
            "Fix login", CaptureSessionId(id => oldId = id), "/handoff skip-notes",
            (Action)(() =>
            {
                handoff = Assert.Single(HandoffFiles());
                Assert.Single(handler.Bodies);
                Assert.Equal(oldId, SessionFiles.IdOf(SessionFiles.Single(Sessions)));
            }),
            "y",
            (Action)(() =>
            {
                Assert.Single(handler.Bodies);
                OtherSessionFile(oldId);
            }),
            "go on", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(2, handler.Bodies.Count);
        string oldFile = SessionStore.PathFor(Sessions, oldId);
        string freshFile = OtherSessionFile(oldId);
        string relative = Path.GetRelativePath(Project, handoff).Replace(Path.DirectorySeparatorChar, '/');
        foreach (string session in new[] { oldFile, freshFile })
        {
            var events = session == freshFile ? SessionFiles.Events(session, repl, "handoff") : SessionFiles.Events(session, "handoff");
            var link = Assert.Single(events);
            Assert.Equal(oldId, link.GetProperty("from").GetString());
            Assert.Equal(SessionFiles.IdOf(freshFile), link.GetProperty("to").GetString());
            Assert.Equal(relative, link.GetProperty("file").GetString());
        }
        Assert.Equal(2, SessionFiles.Transcript(oldFile).Count);

        var fresh = Messages(handler.Bodies[1]);
        Assert.Equal(2, fresh.Count);
        Assert.Equal("system", fresh[0].GetProperty("role").GetString());
        Assert.Equal(FirstTurnContext(AgentMode.Edit) + Handoff.ContextBlock(File.ReadAllText(handoff)) + "\ngo on",
            Assert.Single(UserTexts(handler.Bodies[1])));
    }

    [Theory]
    [InlineData("/handoff skip-notes extra")]
    [InlineData("/handoff skip")]
    [InlineData("/handoff review")]
    [InlineData("/handoff review file extra")]
    public async Task MalformedHandoff_ShowsUsageWithoutWritingOrRequestingNotes(string command)
    {
        var handler = new ScriptedHandler([Content("hello")]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", command, "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("Usage: /handoff, /handoff skip-notes, or /handoff review <file>", _stdout.ToString());
        AssertNoHandoff();
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task SkipNotes_EmptyTranscript_ShowsHelpAndDoesNotOfferHandoff()
    {
        var handler = new ScriptedHandler();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("/help", "/handoff skip-notes", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("/handoff skip-notes   Write the handoff from local facts", _stdout.ToString());
        Assert.Contains("Nothing to hand off: this session has no messages yet.", _stdout.ToString());
        AssertNoHandoff();
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task SkipNotes_RestrictedMode_RequiresProjectTrust()
    {
        var handler = new ScriptedHandler([Content("hello")]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff skip-notes", "/exit"), restricted: true);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("/handoff requires project trust.", _stderr.ToString());
        AssertNoHandoff();
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task SkipNotes_InOneShot_RemainsPromptText()
    {
        var handler = new ScriptedHandler([Content("hello")]);
        await using var repl = await CreateReplAsync(handler, TextReader.Null);

        Assert.Equal(0, await repl.RunOneShotAsync("/handoff skip-notes"));

        Assert.EndsWith("\n/handoff skip-notes", Assert.Single(UserTexts(Assert.Single(handler.Bodies))));
        AssertNoHandoff();
    }

    [Fact]
    public async Task SkipNotes_AtPlanOffer_RunsAsALocalSlashCommand()
    {
        string planPath = Path.Combine(Project, ".agents", "plans", "login.md");
        var handler = new ScriptedHandler(
            [ToolCall("p1", "Write", new { file_path = planPath, content = "# Fix login\n" })],
            [Content("plan written")]);
        await using var repl = await CreateReplAsync(handler,
            new ScriptedInput("Plan the login fix", "/handoff skip-notes", "n", "/exit"), mode: AgentMode.Plan);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(2, handler.Bodies.Count);
        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains("## Active plan\n\n.agents/plans/login.md", text);
        Assert.Contains("The model's notes are missing: skipped at your request", text);
        Assert.Empty(SessionFiles.Events(SessionFiles.Single(Sessions), repl, "planAccepted"));
    }

    [Fact]
    public async Task SkipNotes_WriteFailure_LeavesTheNextPromptInTheOriginalSession()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Handoffs)!);
        File.WriteAllText(Handoffs, "block the handoffs directory");
        var handler = new ScriptedHandler([Content("hello")], [Content("again")]);
        await using var repl = await CreateReplAsync(handler,
            new ScriptedInput("Fix login", "/handoff skip-notes", "next", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("cannot write handoff", _stderr.ToString());
        AssertNoHandoff();
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal("next", UserTexts(handler.Bodies[1]).Last());
        Assert.Empty(SessionFiles.Events(SessionFiles.Single(Sessions), repl, "handoff"));
    }

    private void AssertNoHandoff()
    {
        Assert.Empty(HandoffFiles());
        Assert.DoesNotContain("[Y/e/n]", _stdout.ToString());
    }

    [Fact]
    public async Task CtrlCDuringTheNotesRequest_CancelsTheHandoff()
    {
        ConsoleTerminal? terminal = null;
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("again")])
        {
            OnRequest = index =>
            {
                if (index == 1) terminal!.HandleCancelKey();
            }
        };
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "next", "/exit"),
            terminalCreated: t => terminal = t);

        Assert.Equal(0, await repl.RunAsync());

        // No offer took "next" as its answer: it ran as the next prompt of the same session.
        Assert.Empty(HandoffFiles());
        SessionFiles.Single(Sessions);
        Assert.Equal(3, handler.Bodies.Count);
    }

    [Session.PlatformFact(Session.Needs.Unprivileged)]
    public async Task AFreshSessionFileThatCannotBeCreated_KeepsTheSession_AndPrintsTheError()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("again")]);
        string id = "";
        using (var probe = new FolderProbe(Sessions))
        {
            await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login",
                CaptureSessionId(captured => id = captured), (Action)probe.BlockCreation,
                "/handoff", "y", "next", "/exit"));

            Assert.Equal(0, await repl.RunAsync());
        }

        // The handoff file was written; only the fresh session could not start.
        Assert.Single(HandoffFiles());
        string session = SessionFiles.Single(Sessions);
        Assert.Equal(id, SessionFiles.IdOf(session));
        Assert.Empty(SessionFiles.Events(session, "handoff"));
        Assert.Contains($"cannot create session file {Sessions}", _stderr.ToString());
        // The next prompt continues the old history.
        Assert.Equal(6, Messages(handler.Bodies[2]).Count);
        Assert.Equal("next", SessionFiles.Transcript(session)[^2].Text);
    }

    [Fact]
    public async Task TheFreshSessionRunsSessionStartAsStartup_AndTheNotesRequestRunsNoHooks()
    {
        var hook = new List<HookMatcherEntry> { new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "record")]) };
        var hooks = new HookSettings(SessionStart: hook, UserPromptSubmit: hook, Stop: hook);
        var executor = new RecordingHooks();
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("fresh")]);
        string oldId = "";
        await using var repl = await CreateReplAsync(handler,
            new ScriptedInput("Fix login", CaptureSessionId(id => oldId = id), "/handoff", "y", "go on", "/exit"),
            hooks: hooks, hookExecutor: executor, mode: AgentMode.Plan);

        Assert.Equal(0, await repl.RunAsync());

        string newId = SessionFiles.IdOf(OtherSessionFile(oldId));
        var calls = executor.Payloads.Select(p => (Event: p.GetProperty("hook_event_name").GetString(),
            Session: p.GetProperty("session_id").GetString())).ToList();
        Assert.Equal(
            [
                ("SessionStart", oldId), ("UserPromptSubmit", oldId), ("Stop", oldId),
                ("SessionStart", newId), ("UserPromptSubmit", newId), ("Stop", newId)
            ],
            calls);
        Assert.All(executor.Payloads.Where(p => p.GetProperty("hook_event_name").GetString() == "SessionStart"),
            p => Assert.Equal("startup", p.GetProperty("source").GetString()));
        Assert.StartsWith(FirstTurnContext(AgentMode.Plan) + "<cn-context kind=\"handoff\">\n", UserTexts(handler.Bodies[2]).Single());
    }
}
