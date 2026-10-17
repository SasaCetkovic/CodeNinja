using System.Net;
using System.Runtime.Versioning;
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

    public void Dispose() => Directory.Delete(_root, recursive: true);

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

    private static string Content(string text) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }, TestJson.Options);

    private static string ToolCall(string id, string name, object arguments) =>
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
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        }, TestJson.Options);

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, TextReader input, AgentMode mode = AgentMode.Edit,
        HookSettings? hooks = null, IHookProcessExecutor? hookExecutor = null, Action<ConsoleTerminal>? terminalCreated = null)
    {
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
            {
                ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm")
            },
            Tools: new ToolSettings(MaxIterations: 10),
            Hooks: hooks,
            Jev: new JevSettings(ApiKey: ""));
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, width: 200);
        terminalCreated?.Invoke(terminal);
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], terminal,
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
        Assert.Equal(AgentMode.Edit.ContextBlock() + "\n" + Handoff.ContextBlock(text) + "\ngo on", Text(fresh[1]));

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
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "n", "next", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Single(HandoffFiles());
        string session = SessionFiles.Single(Sessions);
        Assert.Equal(["Fix login", "hello", UserTexts(handler.Bodies[1]).Last(), Notes, "next", "again"],
            SessionFiles.Transcript(session).Select(m => m.Text.Replace(AgentMode.Edit.ContextBlock() + "\n", "")));
        Assert.Empty(SessionFiles.Events(session, "handoff"));
        Assert.Equal(6, Messages(handler.Bodies[2]).Count);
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

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task AFreshSessionFileThatCannotBeCreated_KeepsTheSession_AndPrintsTheError()
    {
        // Windows has no folder mode.
        if (OperatingSystem.IsWindows()) return;
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("again")]);
        string id = "";
        UnixFileMode? mode = null;
        bool writable = false;
        try
        {
            await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login",
                CaptureSessionId(captured => id = captured),
                (Action)(() =>
                {
                    // The session's own files stay writable; only a new file cannot be created next to them.
                    mode = File.GetUnixFileMode(Sessions);
                    File.SetUnixFileMode(Sessions, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead
                        | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    writable = FolderProbe.CanWrite(Sessions);
                }),
                "/handoff", "y", "next", "/exit"));

            Assert.Equal(0, await repl.RunAsync());
        }
        finally
        {
            if (mode is { } original) File.SetUnixFileMode(Sessions, original);
        }

        Assert.NotNull(mode);
        if (writable) return; // Running as root: the folder's mode does not apply.
        // The handoff file was written; only the fresh session could not start.
        Assert.Single(HandoffFiles());
        string session = SessionFiles.Single(Sessions);
        Assert.Equal(id, SessionFiles.IdOf(session));
        Assert.Empty(SessionFiles.Events(session, "handoff"));
        Assert.Contains(_stderr.ToString().Split('\n'), line => line.Contains(Sessions, StringComparison.Ordinal));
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
        Assert.StartsWith(AgentMode.Plan.ContextBlock() + "\n<cn-context kind=\"handoff\">\n", UserTexts(handler.Bodies[2]).Single());
    }
}
