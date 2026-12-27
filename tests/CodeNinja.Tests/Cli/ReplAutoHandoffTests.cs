using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// FR28 through the REPL: the <c>/handoff</c> offer after a too-long rejection only, no automatic handoff in an
/// interactive session, <c>/handoff review</c> (which marks only a file in the handoffs folder) and the unreviewed
/// listing, the editor <c>/handoff review</c> and the offer's <c>e</c> answer open (<c>$EDITOR</c>, else <c>$VISUAL</c>,
/// or the other way round with <c>editor.variable: "VISUAL"</c>), and the one-shot paths that need hooks, a Ctrl+C, a
/// failing write or a fresh session that cannot start.
/// </summary>
// SequentialCli: the editor tests set VISUAL and EDITOR.
[Collection("SequentialCli")]
public sealed partial class ReplAutoHandoffTests : IDisposable
{
    private const string Notes = "### Decisions\n- Keep it.\n\n### Dead ends\n- None.\n\n### Next steps\n- Finish.";
    private const string TooLongBody = "{\"error\":{\"message\":\"This model's maximum context length is 1000 tokens\"}}";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-autohandoff-repl-").FullName;
    private readonly string? _originalVisual = Environment.GetEnvironmentVariable("VISUAL");
    private readonly string? _originalEditor = Environment.GetEnvironmentVariable("EDITOR");
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Handoffs => Path.Combine(Project, ".agents", "handoffs");

    private readonly HermeticUserConfig _user;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public ReplAutoHandoffTests()
    {
        Directory.CreateDirectory(Project);
        _user = new HermeticUserConfig(_root);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable("VISUAL", null);
        Environment.SetEnvironmentVariable("EDITOR", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VISUAL", _originalVisual);
        Environment.SetEnvironmentVariable("EDITOR", _originalEditor);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        _user.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>
    /// Answers each request with the next response: a null response is an HTTP 400 whose body is
    /// <see cref="RejectBody"/>.
    /// </summary>
    private sealed class ScriptedHandler(params string[]?[] responses) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];
        public Action<int>? OnRequest { get; set; }
        public string RejectBody { get; set; } = TooLongBody;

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
            if (chunks == null)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(RejectBody, Encoding.UTF8, "application/json")
                };
            }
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

    /// <summary>Records every hook payload; the first <c>Stop</c> blocks with a reason, every other hook allows.</summary>
    private sealed class StopOnceHooks : IHookProcessExecutor
    {
        public List<JsonElement> Payloads { get; } = [];

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            var payload = JsonDocument.Parse(stdinPayload).RootElement.Clone();
            bool block;
            lock (Payloads)
            {
                Payloads.Add(payload);
                block = payload.GetProperty("hook_event_name").GetString() == "Stop" &&
                        Payloads.Count(p => p.GetProperty("hook_event_name").GetString() == "Stop") == 1;
            }
            string output = block ? JsonSerializer.Serialize(new { decision = "block", reason = "Read the notes too." }, TestJson.Options) : "{}";
            return Task.FromResult(new HookProcessOutput(0, output, "", false, TimeSpan.FromMilliseconds(1)));
        }
    }

    private static string Content(string text) =>
        FakeChatSse.Text(text);

    private static string Usage(long promptTokens) =>
        JsonSerializer.Serialize(new
        {
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = promptTokens, completion_tokens = 3, total_tokens = promptTokens + 3 }
        }, TestJson.Options);

    private static string ToolCall(string id, string name, object arguments) =>
        FakeChatSse.ToolCall(name, arguments, id, finishReason: "tool_calls");

    private string[] ReadNotes(string id, long promptTokens) =>
        [ToolCall(id, "Read", new { file_path = Path.Combine(Project, "notes.txt") }), Usage(promptTokens)];

    private static Settings CreateSettings(int? contextWindow = null, ContextSettings? context = null, HookSettings? hooks = null,
        EditorSettings? editor = null) => new(
        DefaultProfile: "p",
        Profiles: [
            new Profile("p", Model: "m", Endpoint: "https://p.example.com", ApiKey: "k", PromptVariant: "glm",
                ContextWindow: contextWindow)
        ],
        Tools: new ToolSettings(MaxResultChars: 10000, MaxIterations: 10),
        Hooks: hooks,
        Jev: new JevSettings(ApiKey: ""),
        Context: context,
        Editor: editor);

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, ITerminal terminal, Settings? settings = null,
        IHookProcessExecutor? hookExecutor = null, JsonLinesOutput? jsonLines = null)
    {
        settings ??= CreateSettings();
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("p"), terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            InitialMode = AgentMode.Edit, HookExecutor = hookExecutor,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config"),
            JsonLines = jsonLines });
    }

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, TextReader input, Settings? settings = null) =>
        await CreateReplAsync(handler, new ConsoleTerminal(input, _stdout, _stderr, width: 200), settings);

    private string[] HandoffFiles() =>
        Directory.Exists(Handoffs) ? Directory.GetFiles(Handoffs).Order(StringComparer.Ordinal).ToArray() : [];

    private string WriteHandoff(string name, string text)
    {
        Directory.CreateDirectory(Handoffs);
        string path = Path.Combine(Handoffs, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Unreviewed(string task) =>
        $"---\nsourceSession: s\ncreated: 2026-10-05T12:00:00Z\nreviewed: false\n---\n\n## Original task\n\n{task}\n";

    private string Editor(string name, string body) => EditorShell.Script(_root, name, body);

    private string[] StdoutLines() => _stdout.ToString().Split('\n').Select(Prompts.StripAll).ToArray();

    private static List<string> UserTexts(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages").EnumerateArray()
            .Where(m => m.GetProperty("role").GetString() == "user")
            .Select(m => m.GetProperty("content").GetString() ?? "").ToList();
    }

    private static string? LastRole(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("role").GetString();
    }

    [Fact]
    public async Task Interactive_NeverHandsOff_AndOnlyATooLongRejectionOffersHandoff()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        // Two rejections, then a turn over context.handoffPercent: a one-shot run would hand off after it.
        var handler = new ScriptedHandler(null, null, ReadNotes("c1", 990), [Content("Done."), Usage(995)])
        {
            RejectBody = "{\"error\":{\"message\":\"invalid tool schema\"}}"
        };
        string afterOther = "", afterTooLong = "";
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput(
                "Fix login",
                (Action)(() =>
                {
                    afterOther = _stderr.ToString();
                    handler.RejectBody = TooLongBody;
                }),
                "again",
                (Action)(() => afterTooLong = _stderr.ToString()[afterOther.Length..]),
                "Read notes", "/exit"),
            CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 1, MaxHandoffs: 3))))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Contains("HTTP 400", afterOther);
        Assert.DoesNotContain("/handoff", afterOther);
        Assert.Contains("HTTP 400", afterTooLong);
        Assert.Contains("/handoff", afterTooLong);
        Assert.Equal(4, handler.Bodies.Count);
        // One session, no handoff file, and the offer never reaches the transcript.
        string session = SessionFiles.Single(Sessions);
        Assert.Empty(HandoffFiles());
        Assert.DoesNotContain(SessionFiles.Transcript(session), m => m.Text.Contains("/handoff"));
    }

    [Theory]
    [InlineData("y", true)]
    [InlineData("yes", true)]
    [InlineData("n", false)]
    [InlineData("", false)]
    public async Task InteractiveOverflow_RequiresConsent_AndDoesNotRunANotesRequestOrReplayThePrompt(string choice, bool accepted)
    {
        var handler = new ScriptedHandler([Content("First answer")], null, [Content("Done")]);
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("Original task", "Follow-up task", choice, "verify", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Contains("[y/N]", _stderr.ToString());
        Assert.EndsWith("verify", UserTexts(handler.Bodies[^1])[^1]);
        Assert.Equal(accepted ? 2 : 1, SessionFiles.All(Sessions).Count);
        var source = Assert.Single(SessionFiles.All(Sessions), path => SessionFiles.Transcript(path).Any(m => m.Text == "First answer"));
        Assert.Contains(SessionFiles.Transcript(source), m => m.Text.EndsWith("Follow-up task", StringComparison.Ordinal));
        if (accepted)
        {
            var fresh = Assert.Single(UserTexts(handler.Bodies[^1]));
            Assert.Contains("Original task", fresh);
            Assert.Contains("Follow-up task", fresh);
            Assert.Contains(CodeNinja.Session.Handoff.NotesTooFull, File.ReadAllText(Assert.Single(HandoffFiles())));
            Assert.Single(SessionFiles.Events(source, "handoff"));
        }
        else
        {
            Assert.Empty(HandoffFiles());
            Assert.Empty(SessionFiles.Events(source, "handoff"));
            Assert.Equal(3, UserTexts(handler.Bodies[^1]).Count);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestrictedOverflow_NoOffer_NoHandoffOrExtraRequests(bool oneShot)
    {
        var handler = new ScriptedHandler([null]);
        var settings = CreateSettings() with { Restricted = true };
        if (oneShot)
        {
            var json = new JsonLinesOutput(_stdout);
            await using var repl = await CreateReplAsync(handler, new OneShotTerminal(_stdout, _stderr, jsonLines: json), settings, jsonLines: json);
            Assert.Equal(1, await repl.RunOneShotAsync("go"));
            Assert.Contains("Handoff requires project trust", _stdout.ToString());
        }
        else
        {
            await using var repl = await CreateReplAsync(handler, new ScriptedInput("go", "/exit"), settings);
            Assert.Equal(0, await repl.RunAsync());
            Assert.DoesNotContain("[y/N]", _stderr.ToString());
        }

        Assert.Contains("Handoff requires project trust", _stderr.ToString());
        Assert.Single(handler.Bodies);
        Assert.Empty(HandoffFiles());
    }

    [Fact]
    public async Task NotesOverflow_UsesDeterministicHandoff_AndRecordsUsageButNoAssistantForTheFailure()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        var handler = new ScriptedHandler(ReadNotes("c1", 100), ReadNotes("c2", 900), null, [Content("Done")]);
        var json = new JsonLinesOutput(_stdout);
        await using var repl = await CreateReplAsync(handler, new OneShotTerminal(_stdout, _stderr, jsonLines: json),
            CreateSettings(1000, new ContextSettings(HandoffPercent: 50, MaxHandoffs: 1)), jsonLines: json);
        Assert.Equal(0, await repl.RunOneShotAsync("Read notes"));
        Assert.Equal(4, handler.Bodies.Count);
        Assert.Equal(CodeNinja.Session.Handoff.NotesPrompt, UserTexts(handler.Bodies[2])[^1]);
        Assert.Contains(CodeNinja.Session.Handoff.NotesTooFull, UserTexts(handler.Bodies[^1]).Single());
        var events = _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        Assert.Equal(["usage", "handoff", "usage", "assistant", "result"], events.TakeLast(5).Select(Type));
        Assert.Equal("error", events[^5].GetProperty("outcome").GetString());
        Assert.Equal("handoff", events[^5].GetProperty("purpose").GetString());
    }

    [Fact]
    public async Task Review_AfterASavedEdit_MarksTheFile_AndTheListingDropsIt()
    {
        using var shell = new EditorShell();
        string path = WriteHandoff("20261005T110000Z-a.md", Unreviewed("a"));
        string outside = Path.Combine(Project, "outside.md");
        File.WriteAllText(outside, Unreviewed("o"));
        string appending = Editor("append.sh", "printf 'Checked.\\n' >> \"$1\"");
        Environment.SetEnvironmentVariable("VISUAL", appending);
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput(
            "/handoff review outside.md", "/handoff review ../outside.md", "/handoff review .agents/handoffs/../../outside.md",
            "/handoff review 20261005T110000Z-a.md", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(Unreviewed("a").Replace("reviewed: false", "reviewed: true") + "Checked.\n", File.ReadAllText(path));
        // A path outside the handoffs folder is refused: the editor never opens it.
        Assert.Equal(Unreviewed("o"), File.ReadAllText(outside));
        // The listing before the banner named the file.
        Assert.Contains("20261005T110000Z-a.md", StdoutLines()[0]);

        _stdout.GetStringBuilder().Clear();
        await using (var again = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput("/exit")))
        {
            Assert.Equal(0, await again.RunAsync());
        }
        Assert.DoesNotContain("20261005T110000Z-a.md", _stdout.ToString());
    }

    /// <summary>
    /// With both variables set, review opens the one <c>editor.variable</c> names (<c>EDITOR</c> when unset) and marks
    /// the file; the other variable holds <c>false</c>, which would leave it unmarked.
    /// </summary>
    [Theory]
    [InlineData(null, "EDITOR", "VISUAL")]
    [InlineData("VISUAL", "VISUAL", "EDITOR")]
    public async Task Review_WithBothVariablesSet_OpensTheOneEditorVariableNames(string? variable, string working, string failing)
    {
        using var shell = new EditorShell();
        string path = WriteHandoff("20261005T110000Z-a.md", Unreviewed("a"));
        Environment.SetEnvironmentVariable(working, Editor("append.sh", "printf 'Checked.\\n' >> \"$1\""));
        Environment.SetEnvironmentVariable(failing, "false");
        var settings = CreateSettings(editor: variable is null ? null : new EditorSettings(variable));
        await using (var repl = await CreateReplAsync(new ScriptedHandler(),
            new ScriptedInput("/handoff review 20261005T110000Z-a.md", "/exit"), settings))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(Unreviewed("a").Replace("reviewed: false", "reviewed: true") + "Checked.\n", File.ReadAllText(path));
        Assert.DoesNotContain("exited with code", _stderr.ToString());
    }

    [Fact]
    public async Task OfferEditAnswer_WithBothVariablesSet_OpensEDITOR_AndTheEditedFileReachesTheFreshSession()
    {
        using var shell = new EditorShell();
        Environment.SetEnvironmentVariable("EDITOR", Editor("append.sh", "printf 'Edited in EDITOR.\\n' >> \"$1\""));
        Environment.SetEnvironmentVariable("VISUAL", "false");
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("continuing")]);
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "e", "go on", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(3, handler.Bodies.Count);
        string fresh = UserTexts(handler.Bodies[2]).Single();
        Assert.Contains("Edited in EDITOR.", fresh);
        Assert.EndsWith("go on", fresh);
        Assert.EndsWith("Edited in EDITOR.\n", File.ReadAllText(Assert.Single(HandoffFiles())));
        Assert.DoesNotContain("exited with code", _stderr.ToString());
    }

    [Fact]
    public async Task EditorFailure_LeavesReviewPending_AndRepeatsTheHandoffOffer()
    {
        string path = WriteHandoff("pending.md", Unreviewed("a"));
        string editor = Editor("fail.sh", "exit 7");
        Environment.SetEnvironmentVariable("EDITOR", editor);
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("again")]);
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput(
            "/handoff review pending.md", "Fix login", "/handoff", "e", "n", "next", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(2, _stderr.ToString().Split(EditorShell.Failure(editor)).Length - 1);
        Assert.Equal(Unreviewed("a"), File.ReadAllText(path));
        Assert.Equal(2, _stdout.ToString().Split("Start a fresh session from it?").Length - 1);
        string session = SessionFiles.Single(Sessions);
        Assert.Empty(SessionFiles.Events(session, "handoff"));
        Assert.Equal("next", SessionFiles.Transcript(session)[^2].Text);
    }

    [Fact]
    public async Task WithNeitherVariableSet_TheEditAnswerAndReview_NameEDITORFirst_AndChangeNothing()
    {
        string path = WriteHandoff("20261005T110000Z-a.md", Unreviewed("a"));
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)]);
        await using (var repl = await CreateReplAsync(handler,
            new ScriptedInput("Fix login", "/handoff", "e", "n", "/handoff review 20261005T110000Z-a.md", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        string stdout = _stdout.ToString();
        Assert.Contains("Editing the handoff needs an editor: set $EDITOR or $VISUAL (for example, export EDITOR=nano)", stdout);
        Assert.Contains("Reviewing a handoff needs an editor: set $EDITOR or $VISUAL (for example, export EDITOR=nano)", stdout);
        Assert.Equal(Unreviewed("a"), File.ReadAllText(path));
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Fact]
    public async Task OneShot_AStopHookContinuationOverTheThreshold_HandsOff()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        var hook = new List<HookMatcherEntry> { new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "record")]) };
        var hooks = new HookSettings(SessionStart: hook, UserPromptSubmit: hook, Stop: hook);
        var executor = new StopOnceHooks();
        var handler = new ScriptedHandler(
            [Content("First answer."), Usage(100)],
            ReadNotes("c1", 900),
            [Content(Notes), Usage(920)],
            [Content("Done."), Usage(150)]);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var settings = CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 50), hooks);
        await using var repl = await CreateReplAsync(handler, new OneShotTerminal(stdout, stderr), settings, executor);

        int exitCode = await repl.RunOneShotAsync("Read notes");

        Assert.True(exitCode == 0, stderr.ToString());
        Assert.Equal("Done." + stdout.NewLine, stdout.ToString());
        string handoff = Assert.Single(HandoffFiles());
        Assert.Contains(Path.GetFileName(handoff), stderr.ToString());
        Assert.Equal("Read the notes too.", UserTexts(handler.Bodies[1])[^1]);
        // The notes request's answer is in the file, and the fresh session's one user message carries it.
        Assert.Contains("- Keep it.", File.ReadAllText(handoff));
        Assert.Contains("- Keep it.", UserTexts(handler.Bodies[3]).Single());

        // No Stop hook for the turn that handed off, and no UserPromptSubmit for the continue prompt.
        var calls = executor.Payloads.Select(p => (Event: p.GetProperty("hook_event_name").GetString(),
            Session: p.GetProperty("session_id").GetString())).ToList();
        string? oldId = calls[0].Session, newId = calls[^1].Session;
        Assert.NotEqual(oldId, newId);
        Assert.Equal(
            [
                ("SessionStart", oldId), ("UserPromptSubmit", oldId), ("Stop", oldId),
                ("SessionStart", newId), ("Stop", newId)
            ],
            calls);
        Assert.Equal(new[] { oldId, newId }.Order(StringComparer.Ordinal),
            SessionFiles.All(Sessions).Select(SessionFiles.IdOf).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OneShot_CtrlCDuringTheNotesRequest_Exits1_CanceledWithoutAFreshSession()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        OneShotTerminal? terminal = null;
        var handler = new ScriptedHandler(ReadNotes("c1", 100), ReadNotes("c2", 900), [Content(Notes)])
        {
            OnRequest = index =>
            {
                if (index == 2) terminal!.HandleCancelKey();
            }
        };
        var stdout = new StringWriter();
        var jsonLines = new JsonLinesOutput(stdout);
        terminal = new OneShotTerminal(stdout, _stderr, jsonLines: jsonLines);
        await using var repl = await CreateReplAsync(handler, terminal, CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 50)),
            jsonLines: jsonLines);

        Assert.Equal(1, await repl.RunOneShotAsync("Read notes"));

        Assert.Single(SessionFiles.All(Sessions));
        Assert.Empty(HandoffFiles());
        Assert.Equal(3, handler.Bodies.Count);
        // The third request is the notes request: it ends with a user message, not the second Read's result.
        Assert.Equal("user", LastRole(handler.Bodies[2]));
        var last = JsonDocument.Parse(stdout.ToString().TrimEnd('\n').Split('\n')[^1]).RootElement;
        Assert.Equal("error", last.GetProperty("type").GetString());
        Assert.True(last.GetProperty("canceled").GetBoolean());
        Assert.DoesNotContain("\"type\":\"handoff\"", stdout.ToString());
    }

    [Fact]
    public async Task OneShot_AFailedWrite_Exits1_WithThePrintedReason()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        Directory.CreateDirectory(Path.Combine(Project, ".agents"));
        File.WriteAllText(Handoffs, "a file where the folder should be");
        var handler = new ScriptedHandler(ReadNotes("c1", 100), ReadNotes("c2", 900), [Content(Notes)]);
        var stdout = new StringWriter();
        var jsonLines = new JsonLinesOutput(stdout);
        var terminal = new OneShotTerminal(stdout, _stderr, jsonLines: jsonLines);
        await using var repl = await CreateReplAsync(handler, terminal, CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 50)),
            jsonLines: jsonLines);

        Assert.Equal(1, await repl.RunOneShotAsync("Read notes"));

        Assert.Single(SessionFiles.All(Sessions));
        var last = JsonDocument.Parse(stdout.ToString().TrimEnd('\n').Split('\n')[^1]).RootElement;
        Assert.Equal("error", last.GetProperty("type").GetString());
        string message = last.GetProperty("message").GetString()!;
        Assert.Contains("handoffs", message);
        Assert.Contains(message, _stderr.ToString().ReplaceLineEndings("\n").Split('\n'));
        Assert.False(last.GetProperty("canceled").GetBoolean());
    }

    [Session.PlatformFact(Session.Needs.Unprivileged)]
    public async Task OneShot_AFreshSessionThatCannotStart_Exits1_WithAnError()
    {
        File.WriteAllText(Path.Combine(Project, "notes.txt"), "first line\n");
        var handler = new ScriptedHandler(ReadNotes("c1", 100), ReadNotes("c2", 900), [Content(Notes)]);
        var stdout = new StringWriter();
        var jsonLines = new JsonLinesOutput(stdout);
        var terminal = new OneShotTerminal(stdout, _stderr, jsonLines: jsonLines);
        int exitCode;
        using (var probe = new FolderProbe(Sessions))
        {
            // At the notes request the session's own files exist; from then on no new file can be created next to them.
            handler.OnRequest = index => { if (index == 2) probe.BlockCreation(); };
            await using var repl = await CreateReplAsync(handler, terminal,
                CreateSettings(contextWindow: 1000, new ContextSettings(HandoffPercent: 50)), jsonLines: jsonLines);
            exitCode = await repl.RunOneShotAsync("Read notes");
        }

        Assert.Equal(3, handler.Bodies.Count);
        Assert.Single(HandoffFiles());
        Assert.Equal(1, exitCode);
        Assert.Single(SessionFiles.All(Sessions));
        var last = JsonDocument.Parse(stdout.ToString().TrimEnd('\n').Split('\n')[^1]).RootElement;
        Assert.Equal("error", last.GetProperty("type").GetString());
        Assert.StartsWith($"cannot create session file {Sessions}", last.GetProperty("message").GetString());
        Assert.False(last.GetProperty("canceled").GetBoolean());
    }
}
