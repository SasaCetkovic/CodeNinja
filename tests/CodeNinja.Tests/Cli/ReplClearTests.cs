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
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// <c>/clear</c> through the REPL: the fresh session and its first request, the old session file left as it was, an
/// empty session, an argument, the goal, the screen clear on an interactive terminal, a fresh session that cannot be
/// bound, <c>SessionStart</c> with source <c>clear</c>, and <c>/help</c>, with real git in temporary folders.
/// </summary>
public sealed class ReplClearTests : IDisposable
{
    private const string ClearScreen = "\u001b[H\u001b[2J";
    private const string ClearHelp = "  /clear                Clear the conversation and continue in a fresh session";

    private static readonly ConsoleKeyInfo Enter = new('\r', ConsoleKey.Enter, false, false, false);

    private readonly string _root = Directory.CreateTempSubdirectory("cn-clear-repl-").FullName;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplClearTests()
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

    /// <summary>Typed input: a string is a line, a function gives the line when it is read, and an action runs before the next line.</summary>
    private sealed class ScriptedInput(params object[] items) : TextReader
    {
        private readonly Queue<object> _items = new(items);

        public override string? ReadLine()
        {
            while (_items.TryDequeue(out var item))
            {
                if (item is Action action) action();
                else if (item is Func<string> line) return line();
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

    private static string[] Answer(string text) => [Content(text)];

    /// <summary>An answer whose usage chunk reports <paramref name="promptTokens"/> prompt tokens.</summary>
    private static string[] Answer(string text, long promptTokens) =>
    [
        Content(text),
        JsonSerializer.Serialize(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = promptTokens, completion_tokens = 3, total_tokens = promptTokens + 3 } }, TestJson.Options)
    ];

    private static string[] Verdict(string verdict, string reason) =>
        [Content(JsonSerializer.Serialize(new { verdict, reason }, TestJson.Options))];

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

    /// <summary>Keys for the line editor: a string is typed character by character, then Enter; the keys end with <c>/exit</c>.</summary>
    private static Func<ConsoleKeyInfo> Lines(params string[] lines)
    {
        var queue = new Queue<ConsoleKeyInfo>(lines.Append("/exit")
            .SelectMany(line => line.Select(c => new ConsoleKeyInfo(c, 0, false, false, false)).Append(Enter)));
        return () => queue.Count > 0 ? queue.Dequeue() : throw new InvalidOperationException("stdin closed");
    }

    /// <summary>
    /// Profile <c>p</c>, the default, and profile <c>q</c> with another prompt variant, so another prefix; both with
    /// <paramref name="window"/>, and <c>context.warnPercent</c> when <paramref name="warnPercent"/> is given.
    /// </summary>
    private static Settings CreateSettings(HookSettings? hooks = null, int? window = null, int? warnPercent = null) => new(
        DefaultProfile: "p",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "glm",
                ContextWindow: window),
            ["q"] = new Profile(ModelId: "qm", Provider: new ProviderSettings("https://p.example.com", "k"), PromptVariant: "deepseek",
                ContextWindow: window)
        },
        Tools: new ToolSettings(MaxIterations: 10),
        Hooks: hooks,
        Jev: new JevSettings(ApiKey: ""),
        Context: warnPercent is int percent ? new ContextSettings(percent) : null);

    /// <param name="readKey">When set, the terminal reads with the line editor, as an interactive one does.</param>
    /// <param name="clientFactory">The provider clients; one over <paramref name="handler"/> when null.</param>
    /// <param name="settings">The settings; <see cref="CreateSettings"/> with <paramref name="hooks"/> when null.</param>
    private async Task<Repl> CreateReplAsync(ScriptedHandler handler, TextReader? input = null, AgentMode mode = AgentMode.Edit,
        HookSettings? hooks = null, IHookProcessExecutor? hookExecutor = null, Func<ConsoleKeyInfo>? readKey = null,
        Func<Profile, IChatClient>? clientFactory = null, Settings? settings = null)
    {
        settings ??= CreateSettings(hooks);
        var terminal = new ConsoleTerminal(input ?? new StringReader(""), _stdout, _stderr, width: 200, readKey: readKey);
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], terminal,
            new ReplOptions { ClientFactory = clientFactory ?? (p => new ChatCompletionsClient(new HttpClient(handler), p)), SessionFolder = Sessions,
            ProfileName = "p", InitialMode = mode, HookExecutor = hookExecutor,
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "config") });
    }

    /// <summary>Runs before the next line: the id of the folder's only session.</summary>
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

    /// <summary>Stdout's lines with the REPL prompts that precede typed input removed.</summary>
    private string[] StdoutLines() =>
        _stdout.ToString().Split('\n').Select(line => Regex.Replace(line, "^((ask|plan|edit)> )+", "")).ToArray();

    private static int CountOf(string text, string value) => Regex.Matches(text, Regex.Escape(value)).Count;

    [Fact]
    public async Task HappyPath_StartsAFreshSession_WithAnEmptyConversation_AndLeavesTheOldFileAsItWas()
    {
        TestGit.Run(Project, "init", "-q");
        Directory.CreateDirectory(Path.Combine(Project, "src"));
        File.WriteAllText(Path.Combine(Project, "src", "a.cs"), "class A { }\n");
        TestGit.Commit(Project);
        var handler = new ScriptedHandler(
            [ToolCall("e1", "Edit", new { file_path = Path.Combine(Project, "src", "a.cs"), old_string = "A", new_string = "B" })],
            Answer("done"),
            Answer("fresh"));
        string oldId = "";
        string before = "";
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("Fix login",
            CaptureSessionId(id => oldId = id),
            (Action)(() => before = LockedFile.Read(SessionStore.PathFor(Sessions, oldId))),
            "/clear", "go on", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        string oldFile = SessionStore.PathFor(Sessions, oldId);
        string newFile = OtherSessionFile(oldId);
        string newId = SessionFiles.IdOf(newFile);
        Assert.True(Guid.TryParse(newId, out var parsed) && parsed.Version == 7);
        Assert.Equal(2, SessionFiles.All(Sessions).Count);
        Assert.Contains($"Cleared: started session {newId} (profile 'p', mode 'edit'). /resume {oldId} returns to the previous one.", StdoutLines());
        Assert.DoesNotContain("cannot", _stderr.ToString());

        // No request for /clear, and no handoff file. The fresh session's first request holds the same prefix and tools
        // and one user message: the mode block and the prompt.
        Assert.Equal(3, handler.Bodies.Count);
        Assert.False(Directory.Exists(Path.Combine(Project, ".agents")));
        var fresh = Messages(handler.Bodies[2]);
        Assert.Equal(2, fresh.Count);
        Assert.Equal(Text(Messages(handler.Bodies[0])[0]), Text(fresh[0]));
        Assert.Equal(AgentMode.Edit.ContextBlock() + "\ngo on", Text(fresh[1]));
        using (var first = JsonDocument.Parse(handler.Bodies[0]))
        using (var next = JsonDocument.Parse(handler.Bodies[2]))
        {
            Assert.Equal(first.RootElement.GetProperty("tools").GetRawText(), next.RootElement.GetProperty("tools").GetRawText());
        }

        // The old file is byte for byte as it was before /clear; the fresh one has its header, its own baseline and its
        // own turn, and neither links to the other.
        Assert.NotEmpty(before);
        Assert.Equal(Encoding.UTF8.GetBytes(before), File.ReadAllBytes(oldFile));
        var newLines = SessionFiles.Lines(newFile);
        Assert.Equal("header", newLines[0].GetProperty("t").GetString());
        Assert.Equal("p", newLines[0].GetProperty("profile").GetString());
        Assert.Equal("baseline", newLines[1].GetProperty("kind").GetString());
        Assert.Equal("mode", newLines[2].GetProperty("kind").GetString());
        Assert.Equal("edit", newLines[2].GetProperty("mode").GetString());
        Assert.NotEqual(SessionFiles.Events(oldFile, "baseline").Single().GetProperty("tree").GetString(),
            newLines[1].GetProperty("tree").GetString());
        Assert.Equal(["go on", "fresh"], SessionFiles.Transcript(newFile).Select(m => m.Text.Split('\n')[^1]));
        Assert.Empty(SessionFiles.Events(oldFile, "handoff"));
        Assert.Empty(SessionFiles.Events(newFile, "handoff"));

        // No screen clear on a terminal that is not interactive.
        Assert.DoesNotContain("\u001b[2J", _stdout.ToString());
        Assert.Equal(1, CountOf(File.ReadAllText(Path.Combine(Sessions, newId + ".log.jsonl")), "\"kind\":\"provider\""));
    }

    [Fact]
    public async Task AnEmptySession_HasNothingToClear_AndKeepsItsId()
    {
        var hook = new List<HookMatcherEntry> { new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "record")]) };
        var executor = new RecordingHooks();
        var handler = new ScriptedHandler(Answer("hello"));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/clear", "hi", "/exit"),
            hooks: new HookSettings(SessionStart: hook), hookExecutor: executor))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Contains("Nothing to clear: this session has no messages yet.", StdoutLines());
        Assert.DoesNotContain(StdoutLines(), line => line.StartsWith("Cleared:", StringComparison.Ordinal));
        string session = SessionFiles.Single(Sessions);
        Assert.Equal(["hi", "hello"], SessionFiles.Transcript(session).Select(m => m.Text.Split('\n')[^1]));
        var start = Assert.Single(executor.Payloads);
        Assert.Equal(SessionFiles.IdOf(session), start.GetProperty("session_id").GetString());
        Assert.Equal("startup", start.GetProperty("source").GetString());
    }

    [Fact]
    public async Task AnArgument_PrintsTheUsage_AndChangesNothing()
    {
        var handler = new ScriptedHandler(Answer("hello"), Answer("again"));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("hi", "/clear now", "next", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Contains("Usage: /clear", StdoutLines());
        Assert.DoesNotContain(StdoutLines(), line => line.StartsWith("Cleared:", StringComparison.Ordinal));
        string session = SessionFiles.Single(Sessions);
        Assert.Equal(["hi", "hello", "next", "again"], SessionFiles.Transcript(session).Select(m => m.Text.Split('\n')[^1]));
        Assert.Equal(4, Messages(handler.Bodies[1]).Count);
    }

    [Fact]
    public async Task AnActiveGoal_StaysWithTheOldSession_AndTheFreshOneHasNone()
    {
        // The directive's check gives no verdict, which pauses the goal and leaves it set.
        var handler = new ScriptedHandler(Answer("working"), Answer("garbage"), Answer("hello"));
        string oldId = "";
        await using (var repl = await CreateReplAsync(handler,
            new ScriptedInput("/goal tests pass", CaptureSessionId(id => oldId = id), "/clear", "/goal", "hi", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Contains("No goal set. Usage: /goal <condition>, /goal clear", StdoutLines());
        // The fresh session's prompt carries no goal block and gets no check.
        Assert.Equal(3, handler.Bodies.Count);
        Assert.Equal(AgentMode.Edit.ContextBlock() + "\nhi", Text(Messages(handler.Bodies[2]).Last()));
        string oldFile = SessionStore.PathFor(Sessions, oldId);
        string newFile = OtherSessionFile(oldId);
        Assert.Empty(SessionFiles.Events(newFile, "goal"));
        var latest = SessionFiles.Events(oldFile, "goal")[^1];
        Assert.Equal("tests pass", latest.GetProperty("condition").GetString());
        Assert.False(latest.TryGetProperty("outcome", out _));
    }

    [Fact]
    public async Task ASessionAHandoffJustStarted_IsCleared_OfItsHandoffBlockAndGoal_AndTheFileStays()
    {
        // The directive's check gives no verdict, so the goal stays set and the handoff carries it.
        var handler = new ScriptedHandler(Answer("working"), Answer("garbage"), Answer("### Next steps\n- Go on."), Answer("fresh"));
        string oldId = "";
        string handoffId = "";
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal tests pass",
            CaptureSessionId(id => oldId = id), "/handoff", "y",
            (Action)(() => handoffId = SessionFiles.IdOf(OtherSessionFile(oldId))),
            "/clear", "/goal", "go on", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var stdout = StdoutLines();
        Assert.DoesNotContain("Nothing to clear: this session has no messages yet.", stdout);
        Assert.Contains(stdout, line => line.StartsWith("Cleared: started session ", StringComparison.Ordinal)
                                        && line.EndsWith($"/resume {handoffId} returns to the previous one.", StringComparison.Ordinal));
        Assert.Contains("No goal set. Usage: /goal <condition>, /goal clear", stdout);

        // The cleared session's prompt carries neither the handoff block nor the goal block, and gets no check.
        Assert.Equal(4, handler.Bodies.Count);
        var fresh = Messages(handler.Bodies[3]);
        Assert.Equal(2, fresh.Count);
        Assert.Equal(AgentMode.Edit.ContextBlock() + "\ngo on", Text(fresh[1]));
        Assert.Equal(3, SessionFiles.All(Sessions).Count);

        // The handoff file is still there to use again.
        Assert.Single(Directory.GetFiles(Path.Combine(Project, ".agents", "handoffs"), "*.md"));
    }

    [Fact]
    public async Task AnAchievedGoal_IsNotTheFreshSessionsLastAchievedGoal()
    {
        var handler = new ScriptedHandler(Answer("working"), Verdict("met", "Done."));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal tests pass", "/goal", "/clear", "/goal", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var lines = StdoutLines();
        int cleared = Array.FindIndex(lines, line => line.StartsWith("Cleared:", StringComparison.Ordinal));
        Assert.Contains(lines[..cleared], line => line.StartsWith("No goal set. Last achieved: tests pass", StringComparison.Ordinal));
        Assert.Equal("No goal set. Usage: /goal <condition>, /goal clear", lines[cleared + 1]);
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Fact]
    public async Task AnInteractiveTerminal_ClearsTheScreenRightBeforeTheClearedLine()
    {
        var handler = new ScriptedHandler(Answer("hello"), Answer("fresh"));
        await using (var repl = await CreateReplAsync(handler, readKey: Lines("/clear", "hi", "/clear", "next")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        string stdout = _stdout.ToString();
        Assert.Equal(1, CountOf(stdout, ClearScreen));
        Assert.Contains(ClearScreen + "Cleared: started session ", stdout);
        // The empty session's /clear came first and cleared nothing.
        Assert.True(stdout.IndexOf("Nothing to clear: this session has no messages yet.", StringComparison.Ordinal)
                    < stdout.IndexOf(ClearScreen, StringComparison.Ordinal));
        Assert.Equal(2, SessionFiles.All(Sessions).Count);
        Assert.Equal(2, Messages(handler.Bodies[1]).Count);
    }

    [Fact]
    public async Task AFreshSessionThatCannotBeBound_KeepsTheSession_AndDoesNotClearTheScreen()
    {
        var handler = new ScriptedHandler(Answer("hello"), Answer("again"));
        int calls = 0;
        await using (var repl = await CreateReplAsync(handler, readKey: Lines("hi", "/clear", "next"),
            clientFactory: p => ++calls == 2
                ? throw new InvalidOperationException("no client today")
                : new ChatCompletionsClient(new HttpClient(handler), p)))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.Equal(2, calls);
        Assert.Contains("cannot start a fresh session: no client today", _stderr.ToString().Split('\n'));
        Assert.DoesNotContain(ClearScreen, _stdout.ToString());
        Assert.DoesNotContain("Cleared:", _stdout.ToString());
        // The next prompt continues the old history.
        string session = SessionFiles.Single(Sessions);
        Assert.Equal(["hi", "hello", "next", "again"], SessionFiles.Transcript(session).Select(m => m.Text.Split('\n')[^1]));
        Assert.Equal(4, Messages(handler.Bodies[1]).Count);
    }

    [Fact]
    public async Task TheFreshSessionRunsSessionStartAsClear_ThenUserPromptSubmitOnTheNextPrompt()
    {
        var hook = new List<HookMatcherEntry> { new(Matcher: "*", Hooks: [new HookCommandEntry(Command: "record")]) };
        var hooks = new HookSettings(SessionStart: hook, UserPromptSubmit: hook);
        var executor = new RecordingHooks();
        var handler = new ScriptedHandler(Answer("hello"), Answer("fresh"));
        string oldId = "";
        await using (var repl = await CreateReplAsync(handler,
            new ScriptedInput("hi", CaptureSessionId(id => oldId = id), "/clear", "go on", "/exit"),
            hooks: hooks, hookExecutor: executor, mode: AgentMode.Plan))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        string newId = SessionFiles.IdOf(OtherSessionFile(oldId));
        var calls = executor.Payloads.Select(p => (Event: p.GetProperty("hook_event_name").GetString(),
            Session: p.GetProperty("session_id").GetString(),
            Source: p.TryGetProperty("source", out var source) ? source.GetString() : null)).ToList();
        Assert.Equal(
            [
                ("SessionStart", oldId, "startup"), ("UserPromptSubmit", oldId, null),
                ("SessionStart", newId, "clear"), ("UserPromptSubmit", newId, null)
            ],
            calls);
        Assert.Equal("plan", executor.Payloads[2].GetProperty("permission_mode").GetString());
        Assert.Equal(SessionStore.PathFor(Sessions, newId), executor.Payloads[2].GetProperty("transcript_path").GetString());
        Assert.Contains($"Cleared: started session {newId} (profile 'p', mode 'plan'). /resume {oldId} returns to the previous one.", StdoutLines());
    }

    [Fact]
    public async Task AProfileSwitchBeforeTheFirstPrompt_IsTheFreshFilesHeaderProfileAndPrefix()
    {
        var handler = new ScriptedHandler(Answer("hello"), Answer("fresh"));
        string oldId = "";
        await using (var repl = await CreateReplAsync(handler,
            new ScriptedInput("hi", CaptureSessionId(id => oldId = id), "/clear", "/profile q", "go on", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        string oldFile = SessionStore.PathFor(Sessions, oldId);
        string newFile = OtherSessionFile(oldId);
        using (var request = JsonDocument.Parse(handler.Bodies[1]))
        {
            Assert.Equal("qm", request.RootElement.GetProperty("model").GetString());
        }

        // The header was built at the first prompt: q's name and q's prefix, so no profile event is needed before it.
        var header = SessionFiles.Lines(newFile)[0];
        Assert.Equal("q", header.GetProperty("profile").GetString());
        Assert.NotEqual(SessionFiles.Lines(oldFile)[0].GetProperty("prefix").GetRawText(), header.GetProperty("prefix").GetRawText());
        Assert.Empty(SessionFiles.Events(newFile, "profile"));
        Assert.Empty(SessionFiles.Events(newFile, "prefix"));
        Assert.Equal(["go on", "fresh"], SessionFiles.Transcript(newFile).Select(m => m.Text.Split('\n')[^1]));
    }

    [Fact]
    public async Task ResumingTheOldSession_RestoresItsHistoryAndGoal()
    {
        // The directive's check gives no verdict, which pauses the goal and leaves it set.
        var handler = new ScriptedHandler(Answer("working"), Answer("garbage"), Answer("again"), Answer("garbage"));
        string oldId = "";
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("/goal tests pass", CaptureSessionId(id => oldId = id),
            "/clear", (Func<string>)(() => $"/resume {oldId}"), "next", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var lines = StdoutLines();
        int resumed = Array.IndexOf(lines, $"Resumed session {oldId} (2 messages, profile 'p', mode 'edit').");
        Assert.True(resumed >= 0, _stdout.ToString());
        Assert.Equal("Goal restored: tests pass", lines[resumed + 1]);
        // The next prompt continues the old history, and its turn is checked against the restored goal.
        Assert.Equal(4, handler.Bodies.Count);
        Assert.Equal(["user", "assistant", "user"], Messages(handler.Bodies[2]).Skip(1).Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("working", Text(Messages(handler.Bodies[2])[2]));
        Assert.EndsWith("next", Text(Messages(handler.Bodies[2])[3]));
        Assert.Equal(["tests pass", "working", "next", "again"],
            SessionFiles.Transcript(SessionStore.PathFor(Sessions, oldId)).Select(m => m.Text.Split('\n')[^1]));
    }

    [Fact]
    public async Task TheFreshSession_RearmsTheContextWarning()
    {
        var settings = CreateSettings(window: 100_000, warnPercent: 60);
        var handler = new ScriptedHandler(Answer("a", 62_000), Answer("b", 62_000));
        await using (var repl = await CreateReplAsync(handler, new ScriptedInput("one", "/clear", "two", "/exit"), settings: settings))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var warnings = _stderr.ToString().Split('\n')
            .Where(line => line.Contains("warning: the context is 62% full (context.warnPercent is 60)", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Equal(2, SessionFiles.All(Sessions).Count);
    }

    [Fact]
    public async Task Help_ListsClearDirectlyBeforeHandoff()
    {
        await using (var repl = await CreateReplAsync(new ScriptedHandler(), new ScriptedInput("/help", "/exit")))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        var lines = StdoutLines();
        int clear = Array.IndexOf(lines, ClearHelp);
        Assert.True(clear >= 0, _stdout.ToString());
        Assert.StartsWith("  /handoff              ", lines[clear + 1]);
    }
}
