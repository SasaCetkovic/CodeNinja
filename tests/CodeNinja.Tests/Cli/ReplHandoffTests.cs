using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tests.Tools;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>/handoff</c> through the REPL (FR27): the handoff file, the notes request, the offer, the fresh session and the
/// links between the two session files, with real git and real <c>Bash</c> in temporary folders.
/// </summary>
// SequentialCli: the edit tests set VISUAL and EDITOR.
[Collection("SequentialCli")]
public sealed class ReplHandoffTests : IDisposable
{
    private const string Offer = "Start a fresh session from it? [Y/e/n]";
    private const string Notes = "### Decisions\n- Keep the API.\n\n### Dead ends\n- None.\n\n### Next steps\n- Fix LoginTest.";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-handoff-repl-").FullName;
    private readonly string? _originalVisual = Environment.GetEnvironmentVariable("VISUAL");
    private readonly string? _originalEditor = Environment.GetEnvironmentVariable("EDITOR");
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
        Environment.SetEnvironmentVariable("VISUAL", null);
        Environment.SetEnvironmentVariable("EDITOR", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VISUAL", _originalVisual);
        Environment.SetEnvironmentVariable("EDITOR", _originalEditor);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>Answers each request with the next response; a null response is an HTTP 400 error.</summary>
    private sealed class ScriptedHandler(params string[]?[] responses) : HttpMessageHandler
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
            if (chunks == null)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"context too long\"}}", Encoding.UTF8, "application/json")
                };
            }
            var sse = string.Concat(chunks.Select(c => $"data: {c}\n\n")) + "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>Typed input: a string is a line, a function computes one, and an action runs before the next line.</summary>
    private sealed class ScriptedInput(params object[] items) : TextReader
    {
        private readonly Queue<object> _items = new(items);

        public override string? ReadLine()
        {
            while (_items.TryDequeue(out var item))
            {
                switch (item)
                {
                    case Action action:
                        action();
                        break;
                    case Func<string> line:
                        return line();
                    default:
                        return (string)item;
                }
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
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } });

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
                            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        });

    private static Settings CreateSettings(HookSettings? hooks = null, HandoffSettings? handoff = null,
        int? contextWindow = null, int maxResultChars = 10000) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm",
                ContextWindow: contextWindow)
        },
        Tools: new ToolSettings(MaxResultChars: maxResultChars, MaxIterations: 10),
        Hooks: hooks,
        Jev: new JevSettings(ApiKey: ""),
        Handoff: handoff);

    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, TextReader input, AgentMode mode = AgentMode.Edit,
        HookSettings? hooks = null, HandoffSettings? handoff = null, IHookProcessExecutor? hookExecutor = null,
        Action<ConsoleTerminal>? terminalCreated = null, Settings? settings = null, Action<int>? onExit = null)
    {
        settings ??= CreateSettings(hooks, handoff);
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: onExit, width: 200);
        terminalCreated?.Invoke(terminal);
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], terminal,
            new ReplOptions { ClientFactory = p => new ChatCompletionsClient(new HttpClient(handler), p), SessionFolder = Sessions, ProfileName = "p",
            InitialMode = mode, HookExecutor = hookExecutor,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });
    }

    private void WriteFile(string relative, string text)
    {
        string path = Path.Combine(Project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void InitRepository()
    {
        TestGit.Run(Project, "init", "-q");
        WriteFile(Path.Combine("src", "a.cs"), "class A { }\n");
        WriteFile("b.txt", "b\n");
        TestGit.Commit(Project);
    }

    private static List<JsonElement> FileLines(string path) =>
        LockedFile.Read(path).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToList();

    private static List<JsonElement> Events(string path, string kind) =>
        FileLines(path).Where(l => l.GetProperty("t").GetString() == "event" && l.GetProperty("kind").GetString() == kind).ToList();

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

    private string SessionFile(string id) => SessionStore.PathFor(Sessions, id);

    private string[] HandoffFiles() =>
        Directory.Exists(Handoffs) ? Directory.GetFiles(Handoffs).Order(StringComparer.Ordinal).ToArray() : [];

    private string Relative(string path) => Path.GetRelativePath(Project, path).Replace(Path.DirectorySeparatorChar, '/');

    private static int CountOf(string text, string value) => Regex.Matches(text, Regex.Escape(value)).Count;

    [Fact]
    public async Task HappyPath_WritesTheFile_StartsAFreshSession_AndLinksBothFiles()
    {
        InitRepository();
        const string test = "dotnet() { printf 'Failed LoginTest\\nTotal: 1\\n'; return 1; }; dotnet test";
        var handler = new ScriptedHandler(
            [ToolCall("b1", "Bash", new { command = test })],
            [ToolCall("e1", "Edit", new { file_path = Path.Combine(Project, "src", "a.cs"), old_string = "A", new_string = "B" })],
            [Content("done")],
            [Content(Notes)],
            [Content("continuing")]);
        string oldId = "", newId = "";
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "y", "go on", "/exit")))
        {
            oldId = repl.Session.SessionId;
            Assert.Equal(0, await repl.RunAsync());
            newId = repl.Session.SessionId;
            Assert.NotEqual(oldId, newId);
            Assert.True(Guid.TryParse(newId, out var parsed) && parsed.Version == 7);
            Assert.Equal("p", repl.CurrentProfileName);
            Assert.Equal(AgentMode.Edit, repl.Mode);
            // Neither the offer nor a status line reaches a transcript.
            Assert.DoesNotContain(repl.Session.Transcript, m => m.Text.Contains(Offer) || m.Text.Contains("Handoff written"));
        }

        // The file: front matter, the five facts and the model's notes.
        string file = Assert.Single(HandoffFiles());
        string relative = Relative(file);
        Assert.Matches(@"^\.agents/handoffs/\d{8}T\d{6}Z-fix-login\.md$", relative);
        string text = File.ReadAllText(file);
        Assert.Matches($"^---\nsourceSession: {oldId}\ncreated: \\d{{4}}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\dZ\nreviewed: true\n---\n\n", text);
        Assert.Contains("## Original task\n\nFix login\n\n", text);
        Assert.Contains("## Files changed\n\n- M src/a.cs\n\n", text);
        Assert.Contains($"## Commands run\n\n- `{test}` (exit code 1)\n\n", text);
        Assert.Contains($"## Latest test output\n\n`{test}` (exit code 1)\n\n```text\nFailed LoginTest\nTotal: 1\n```\n\n", text);
        Assert.Contains("## Active plan\n\nNone.\n\n", text);
        Assert.EndsWith("## Notes\n\n" + Notes + "\n", text);

        // The terminal: the written line, then the offer, then the start line.
        string stdout = _stdout.ToString();
        int written = stdout.IndexOf($"Handoff written to {relative}\n", StringComparison.Ordinal);
        Assert.True(written >= 0, stdout);
        Assert.True(stdout.IndexOf(Offer, StringComparison.Ordinal) > written);
        Assert.Contains($"Started session {newId} from {relative} (profile 'p', mode 'edit'). Your next prompt carries the handoff.", stdout);

        // The notes request: the stable prefix, the history and the handoff prompt, with the tools and tool_choice none.
        Assert.Equal(5, handler.Bodies.Count);
        using (var first = JsonDocument.Parse(handler.Bodies[0]))
        using (var notes = JsonDocument.Parse(handler.Bodies[3]))
        {
            Assert.Equal("none", notes.RootElement.GetProperty("tool_choice").GetString());
            Assert.Equal(first.RootElement.GetProperty("tools").GetRawText(), notes.RootElement.GetProperty("tools").GetRawText());
            Assert.Equal(Text(Messages(handler.Bodies[0])[0]), Text(Messages(handler.Bodies[3])[0]));
        }
        Assert.Equal(Handoff.NotesPrompt, UserTexts(handler.Bodies[3]).Last());
        Assert.Equal(8, Messages(handler.Bodies[3]).Count);

        // The fresh session's first request: the prefix and one user message with the mode block, the handoff block
        // and the prompt.
        var fresh = Messages(handler.Bodies[4]);
        Assert.Equal(2, fresh.Count);
        Assert.Equal(Text(Messages(handler.Bodies[0])[0]), Text(fresh[0]));
        Assert.Equal(AgentMode.Edit.ContextBlock() + "\n" + Handoff.ContextBlock(text) + "\ngo on", Text(fresh[1]));

        // Both files hold the same handoff event; the fresh file has it after its header and baseline.
        var oldEvent = Assert.Single(Events(SessionFile(oldId), "handoff"));
        var newLines = FileLines(SessionFile(newId));
        Assert.Equal("header", newLines[0].GetProperty("t").GetString());
        Assert.Equal("p", newLines[0].GetProperty("profile").GetString());
        Assert.Equal("baseline", newLines[1].GetProperty("kind").GetString());
        Assert.Equal("handoff", newLines[2].GetProperty("kind").GetString());
        Assert.Equal("mode", newLines[3].GetProperty("kind").GetString());
        Assert.Equal("edit", newLines[3].GetProperty("mode").GetString());
        Assert.NotEqual(Events(SessionFile(oldId), "baseline").Single().GetProperty("tree").GetString(),
            newLines[1].GetProperty("tree").GetString());
        foreach (var e in new[] { oldEvent, newLines[2] })
        {
            Assert.Equal(oldId, e.GetProperty("from").GetString());
            Assert.Equal(newId, e.GetProperty("to").GetString());
            Assert.Equal(relative, e.GetProperty("file").GetString());
        }
        // The old file ends with the notes request, its answer and the handoff event.
        var oldLines = FileLines(SessionFile(oldId));
        Assert.Equal("handoff", oldLines[^1].GetProperty("kind").GetString());
        Assert.Equal("assistant", oldLines[^2].GetProperty("msg").GetProperty("role").GetString());
        Assert.Equal(Handoff.NotesPrompt, oldLines[^3].GetProperty("msg").GetProperty("contents")[0].GetProperty("text").GetString());

        // The notes request is logged as a provider call of the old session.
        Assert.Equal(4, CountOf(File.ReadAllText(Path.Combine(Sessions, oldId + ".log.jsonl")), "\"kind\":\"provider\""));
        Assert.Equal(1, CountOf(File.ReadAllText(Path.Combine(Sessions, newId + ".log.jsonl")), "\"kind\":\"provider\""));
    }

    [PwshFact]
    public async Task PowerShellSession_RunsTheCommand_AndTheActivityLineAndHandoffShowIt()
    {
        const string command = "Write-Output hi; exit 3";
        var handler = new ScriptedHandler([ToolCall("call_ps", "PowerShell", new { command })], [Content("ran")], [Content(Notes)]);
        var settings = CreateSettings() with { Tools = new ToolSettings(MaxIterations: 10, Shell: "powershell") };
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Run it", "/handoff", "n", "/exit"), settings: settings);

        Assert.Equal(0, await repl.RunAsync());

        var result = repl.Session.Transcript.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Single(r => r.CallId == "call_ps");
        Assert.Equal("hi\nexit code: 3", result.Result as string);
        Assert.Contains("PowerShell Write-Output hi; exit 3\n", _stdout.ToString());
        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains($"## Commands run\n\n- `{command}` (exit code 3)\n\n", text);
    }

    [Fact]
    public async Task Decline_KeepsTheSession_WithOnlyTheRequestAndNotesAdded_OutsideGit()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("again")]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "n", "next", "/exit"));
        string id = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(id, repl.Session.SessionId);
        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains("## Files changed\n\nNot available: not a git repository.\n", text);
        Assert.Contains("## Commands run\n\nNone.\n", text);
        Assert.Contains("## Latest test output\n\nNo test command was run.\n", text);
        Assert.DoesNotContain("Started session", _stdout.ToString());
        Assert.Equal(["Fix login", "hello", Handoff.NotesPrompt, Notes, "next", "again"],
            repl.Session.Transcript.Select(m => m.Text.Replace(AgentMode.Edit.ContextBlock() + "\n", "")));
        Assert.Empty(Events(repl.SessionFilePath, "handoff"));
        Assert.Equal(6, Messages(handler.Bodies[2]).Count);
    }

    [Fact]
    public async Task EndOfInputAtTheOffer_KeepsTheSession()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff"));
        string id = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(id, repl.Session.SessionId);
        Assert.Single(HandoffFiles());
        Assert.Equal(1, CountOf(_stdout.ToString(), Offer));
    }

    [Fact]
    public async Task OtherAnswers_AskAgain()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("fresh")]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "maybe", "/exit", " YES ", "go", "/exit"));
        string id = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        Assert.NotEqual(id, repl.Session.SessionId);
        Assert.Equal(3, CountOf(_stdout.ToString(), Offer));
    }

    [Fact]
    public async Task EditFirst_TheFreshSessionCarriesTheEditedFile()
    {
        string failing = Editor("failing.sh", "exit 3");
        string appending = Editor("append.sh", "printf 'EXTRA\\n' >> \"$1\"");
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("fresh")]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff",
            "e",
            (Action)(() => Environment.SetEnvironmentVariable("EDITOR", failing)), "edit",
            (Action)(() => Environment.SetEnvironmentVariable("VISUAL", appending)), "E",
            "go on", "/exit"));
        string id = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        Assert.NotEqual(id, repl.Session.SessionId);
        Assert.Contains("Editing the handoff needs an editor: set $VISUAL or $EDITOR (for example, export EDITOR=nano)", _stdout.ToString());
        Assert.Contains($"editor '{failing}' exited with code 3", _stderr.ToString());
        Assert.Equal(3, CountOf(_stdout.ToString(), Offer));
        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.EndsWith(Notes + "\nEXTRA\n", text);
        string first = UserTexts(handler.Bodies[2]).Single();
        Assert.Equal(AgentMode.Edit.ContextBlock() + "\n" + Handoff.ContextBlock(text) + "\ngo on", first);
        Assert.Contains("EXTRA", first);
    }

    private string Editor(string name, string body)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    [Fact]
    public async Task NotesFail_TheFileHoldsTheFacts_AndTheOfferIsStillMade()
    {
        var handler = new ScriptedHandler([Content("hello")], null, [Content("fresh")]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "", "go on", "/exit"));
        string id = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains("## Original task\n\nFix login\n", text);
        Assert.Matches("## Notes\n\nThe model's notes are missing: [^\n]+\n$", text);
        Assert.Contains(Offer, _stdout.ToString());
        Assert.NotEqual(id, repl.Session.SessionId);
    }

    [Fact]
    public async Task Chained_KeepsTheFirstSessionsTask()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("fresh")], [Content("second notes")]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "y", "go on", "/handoff", "n", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        string second = HandoffFiles().Select(File.ReadAllText)
            .Single(text => text.Contains($"sourceSession: {repl.Session.SessionId}\n"));
        Assert.Contains("## Original task\n\nFix login\n\n## Files changed", second);
        Assert.EndsWith("## Notes\n\nsecond notes\n", second);
    }

    [Fact]
    public async Task ResumingTheOriginal_ShowsItsHistoryWithOnlyTheRequestAndNotesAdded()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("fresh")]);
        string oldId = "";
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "y", "go on",
            (Func<string>)(() => $"/resume {oldId}"), "/exit"));
        oldId = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(oldId, repl.Session.SessionId);
        Assert.Equal(["Fix login", "hello", Handoff.NotesPrompt, Notes],
            repl.Session.Transcript.Select(m => m.Text.Replace(AgentMode.Edit.ContextBlock() + "\n", "")));
    }

    [Fact]
    public async Task ACustomTestCommandList_PicksThatCommand()
    {
        var handler = new ScriptedHandler(
            [ToolCall("b1", "Bash", new { command = "make() { echo checked; }; make check" })],
            [ToolCall("b2", "Bash", new { command = "dotnet() { echo ignored; }; dotnet test" })],
            [Content("done")],
            [Content(Notes)]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Run checks", "/handoff", "n", "/exit"),
            handoff: new HandoffSettings(["make check"]));

        Assert.Equal(0, await repl.RunAsync());

        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains("## Latest test output\n\n`make() { echo checked; }; make check` (exit code 0)\n\n```text\nchecked\n```\n", text);
    }

    [Fact]
    public async Task Usage_AndAnEmptySession_DoNothing()
    {
        var handler = new ScriptedHandler();
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("/handoff now", "/HANDOFF", "/exit"));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains("Usage: /handoff, or /handoff review <file>\n", _stdout.ToString());
        Assert.Contains("Nothing to hand off: this session has no messages yet.\n", _stdout.ToString());
        Assert.Empty(handler.Bodies);
        Assert.Empty(HandoffFiles());
        Assert.False(File.Exists(repl.SessionFilePath));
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
        string id = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        Assert.Empty(HandoffFiles());
        Assert.DoesNotContain(Offer, _stdout.ToString());
        Assert.Equal(id, repl.Session.SessionId);
        Assert.Equal(3, handler.Bodies.Count);
    }

    [Fact]
    public async Task OldFileAppendFails_TheFreshFileIsDeleted_AndTheSessionStays()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("again")]);
        Repl? repl = null;
        await using (repl = await CreateReplAsync(handler, new ScriptedInput("Fix login",
            (Action)(() => SessionStoreFaults.FailWrites(repl!.Session.Store!, text => text.Contains("\"kind\":\"handoff\""),
                () => new IOException("disk full"))),
            "/handoff", "y", "next", "/exit")))
        {
            string id = repl.Session.SessionId;

            Assert.Equal(0, await repl.RunAsync());

            Assert.Equal(id, repl.Session.SessionId);
            Assert.Contains($"cannot record handoff in {repl.SessionFilePath}: disk full", _stderr.ToString());
            Assert.DoesNotContain("Started session", _stdout.ToString());
            Assert.Equal([id + ".jsonl"], Directory.GetFiles(Sessions, "*.jsonl").Select(Path.GetFileName)
                .Where(name => !name!.EndsWith(".log.jsonl", StringComparison.Ordinal)));
            Assert.Equal(Handoff.NotesPrompt, UserTexts(handler.Bodies[2])[1]);
            Assert.Equal(6, Messages(handler.Bodies[2]).Count);
        }
    }

    [Fact]
    public async Task FreshFileFirstWriteFails_TheFreshFileIsDeleted_AndTheSessionStays()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("again")]);
        string? freshPath = null;
        bool freshFileCreated = false;
        string id;
        string oldPath;
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "y", "next", "/exit")))
        {
            // The fault fires only once the fresh file exists, so its deletion is not trivially true.
            repl.FreshSessionStoreCreated = store =>
            {
                freshPath = store.FilePath;
                SessionStoreFaults.FailWritesFromCreation(store, () => new IOException("disk full"));
                freshFileCreated = File.Exists(store.FilePath);
            };
            id = repl.Session.SessionId;
            oldPath = repl.SessionFilePath;

            Assert.Equal(0, await repl.RunAsync());

            Assert.Equal(id, repl.Session.SessionId);
        }

        Assert.NotNull(freshPath);
        Assert.True(freshFileCreated);
        Assert.Contains($"cannot create session file {freshPath}: disk full", _stderr.ToString());
        Assert.DoesNotContain("Started session", _stdout.ToString());
        Assert.False(File.Exists(freshPath));
        Assert.Equal([id + ".jsonl"], Directory.GetFiles(Sessions, "*.jsonl").Select(Path.GetFileName)
            .Where(name => !name!.EndsWith(".log.jsonl", StringComparison.Ordinal)));
        Assert.DoesNotContain("\"kind\":\"handoff\"", File.ReadAllText(oldPath));
        Assert.Equal(Handoff.NotesPrompt, UserTexts(handler.Bodies[2])[1]);
        Assert.Equal(6, Messages(handler.Bodies[2]).Count);
    }

    [Fact]
    public async Task TheFreshSessionRunsSessionStartAsStartup_AndTheNotesRequestRunsNoHooks()
    {
        var hook = new List<HookMatcherEntry> { new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "record")]) };
        var hooks = new HookSettings(SessionStart: hook, UserPromptSubmit: hook, Stop: hook);
        var executor = new RecordingHooks();
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("fresh")]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "y", "go on", "/exit"),
            hooks: hooks, hookExecutor: executor, mode: AgentMode.Plan);
        string oldId = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        string newId = repl.Session.SessionId;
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
        Assert.Contains("mode 'plan'", _stdout.ToString());
        Assert.StartsWith(AgentMode.Plan.ContextBlock() + "\n<cn-context kind=\"handoff\">\n", UserTexts(handler.Bodies[2]).Single());
    }

    [Fact]
    public async Task TheFreshSessionStartsUnreported_AndItsWarningRearmed()
    {
        static string[] Answer(string text, long promptTokens) =>
        [
            Content(text),
            JsonSerializer.Serialize(new
            {
                choices = Array.Empty<object>(),
                usage = new { prompt_tokens = promptTokens, completion_tokens = 3, total_tokens = promptTokens + 3 }
            })
        ];
        var handler = new ScriptedHandler(Answer("one", 70_000), Answer(Notes, 71_000), Answer("two", 70_000));
        int listed = 0;
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "y",
                (Action)(() => listed = _stdout.ToString().Length), "/context", "go on", "/exit"),
            settings: CreateSettings(contextWindow: 100_000));

        Assert.Equal(0, await repl.RunAsync());

        // Before its first prompt, nothing is reported in the fresh session: the total is an estimate.
        Assert.Contains(ContextUsage.EstimateNote, _stdout.ToString()[listed..]);
        // The warning re-armed although the fill never dropped below context.warnPercent.
        Assert.Equal(
        [
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session",
            "context 70% · 70k / 100k",
            "warning: the context is 70% full (context.warnPercent is 60); type /handoff to continue in a fresh session"
        ], _stderr.ToString().Split('\n')
            .Where(line => line.StartsWith("context ", StringComparison.Ordinal) ||
                           line.StartsWith("warning: the context", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ResumingBeforeTheFirstPrompt_DropsTheHandoffBlock()
    {
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)], [Content("again")]);
        string oldId = "";
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "y",
            (Func<string>)(() => $"/resume {oldId}"), "next", "/exit"));
        oldId = repl.Session.SessionId;

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(oldId, repl.Session.SessionId);
        Assert.Equal(3, handler.Bodies.Count);
        Assert.Equal("next", UserTexts(handler.Bodies[2]).Last());
        Assert.All(UserTexts(handler.Bodies[2]), text => Assert.DoesNotContain("<cn-context kind=\"handoff\">", text));
    }

    [Fact]
    public async Task CtrlCWhileTheEditorRunsAtTheOffer_KeepsTheSession()
    {
        string started = Path.Combine(_root, "started");
        string release = Path.Combine(_root, "release");
        Environment.SetEnvironmentVariable("VISUAL", Editor("wait.sh",
            $": > '{started}'; while [ ! -f '{release}' ]; do sleep 0.05; done; exit 130"));
        ConsoleTerminal? terminal = null;
        var exits = new List<int>();
        var handler = new ScriptedHandler([Content("hello")], [Content(Notes)]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login", "/handoff", "e", "/exit"),
            terminalCreated: t => terminal = t, onExit: exits.Add);
        string id = repl.Session.SessionId;

        var run = Task.Run(() => repl.RunAsync());
        Assert.True(SpinWait.SpinUntil(() => File.Exists(started), TimeSpan.FromSeconds(20)), "the editor never started");
        terminal!.HandleCancelKey();
        File.WriteAllText(release, string.Empty);

        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Empty(exits);
        Assert.Equal(id, repl.Session.SessionId);
        Assert.DoesNotContain("Started session", _stdout.ToString());
        Assert.Equal(1, CountOf(_stdout.ToString(), Offer));
        // A Ctrl+C is Cancelled even when the editor then exits non-zero: no exit-code line.
        Assert.DoesNotContain("exited with code", _stderr.ToString());
        Assert.Equal([id + ".jsonl"], Directory.GetFiles(Sessions, "*.jsonl").Select(Path.GetFileName)
            .Where(name => !name!.EndsWith(".log.jsonl", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TruncatedTestOutput_IsReadFromTheSpillFile()
    {
        const string test = "dotnet() { seq 1 100; return 2; }; dotnet test";
        var handler = new ScriptedHandler(
            [ToolCall("b1", "Bash", new { command = test })],
            [Content("done")],
            [Content(Notes)]);
        await using var repl = await CreateReplAsync(handler, new ScriptedInput("Run the tests", "/handoff", "n", "/exit"),
            settings: CreateSettings(maxResultChars: 50));

        Assert.Equal(0, await repl.RunAsync());

        // The transcript kept only the first 50 characters; the tail comes from the spill file.
        string result = repl.Session.Transcript.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single()
            .Result?.ToString() ?? "";
        Assert.Contains("[output truncated: showing 50 of ", result);
        Assert.DoesNotContain("\n100\n", result);
        Assert.Single(Directory.GetFiles(Path.Combine(Sessions, repl.Session.SessionId + ".spill")));

        string text = File.ReadAllText(Assert.Single(HandoffFiles()));
        Assert.Contains($"## Commands run\n\n- `{test}` (exit code 2)\n", text);
        string tail = string.Join('\n', Enumerable.Range(61, 40));
        Assert.Contains($"## Latest test output\n\n`{test}` (exit code 2)\n\n```text\n{tail}\n```\n", text);
    }
}
