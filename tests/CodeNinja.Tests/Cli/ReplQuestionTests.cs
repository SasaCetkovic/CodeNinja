using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Sub-agent questions through <see cref="TestRepl"/>, with a scripted provider per session: a child's
/// <c>RequestInput</c> is answered by one request on main's provider (a fork answer, the fork's default, "decide
/// yourself" for no default, no verdict or a failed request), whose prefix, history and tools are main's last request's,
/// which runs no hook and leaves main's session file and transcript alone; the root's call is blocked; a typed child whose
/// <c>tools</c> leave it out may still call it; a blank question asks nobody; Ctrl+C cancels a waiting call; and two
/// children's fork requests never overlap. Each question is a session chat record: its <c>question</c> and
/// <c>resolution</c> lines, main getting it labelled in its <c>Agent</c> result, the later fork requests (also after
/// <c>/handoff</c> and <c>/resume</c>, not after <c>/clear</c>) listing it, and a record that cannot be stored.
/// </summary>
public sealed class ReplQuestionTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private const string Question = "Which port should the dev server use?";
    private const string DecideYourself = "No answer is available; decide yourself and state the assumption in your final answer.";
    private readonly string _root = Directory.CreateTempSubdirectory("cn-question-repl-").FullName;
    private readonly EventWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");

    public ReplQuestionTests()
    {
        Directory.CreateDirectory(Project);
        Directory.CreateDirectory(Home);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private const string TooLongBody = "{\"error\":{\"message\":\"This model's maximum context length is 1000 tokens\"}}";

    /// <summary>A response that the provider rejects as too long (HTTP 400), so the request fails.</summary>
    private const string Reject = "REJECT";

    private static Settings Settings(HookSettings? hooks = null) => new(
        DefaultProfile: "parent", Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")
        ],
        // Hermetic: the default router is Jev; an empty key keeps it offline even when TYPESAFE_API_KEY is set.
        Jev: new JevSettings(ApiKey: ""),
        Hooks: hooks);

    private async Task<Repl> CreateAsync(Handler[] handlers, JsonLinesOutput? jsonLines, ITerminal? terminal = null,
        Settings? settings = null, IHookProcessExecutor? hooks = null)
    {
        settings ??= Settings();
        var queue = new Queue<Handler>(handlers);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"),
            terminal ?? new OneShotTerminal(_stdout, _stderr, jsonLines: jsonLines),
            new ReplOptions
            {
                SessionClientFactory = (profile, ids) =>
                {
                    lock (queue) return new ChatCompletionsClient(new HttpClient(queue.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
                },
                SessionFolder = Sessions, ProfileName = "parent", JsonLines = jsonLines, UserHomeOverride = Home, InitialMode = AgentMode.Ask,
                HookExecutor = hooks,
                XdgConfigHomeOverride = Path.Combine(_root, "config"),
                ResolveExecutable = _ => null
            });
    }

    /// <summary>
    /// A provider: <c>respond</c> gets the request number (from 1) and the request, and returns one SSE chunk, or
    /// <see cref="Reject"/>. Requests are recorded in order.
    /// </summary>
    private sealed class Handler(Func<int, JsonElement, CancellationToken, Task<string>> respond) : HttpMessageHandler
    {
        private readonly List<JsonElement> _requests = [];

        public Handler(params string[] rounds) : this(Rounds(rounds))
        {
        }

        public JsonElement[] Requests
        {
            get
            {
                lock (_requests) return _requests.ToArray();
            }
        }

        private static Func<int, JsonElement, CancellationToken, Task<string>> Rounds(string[] rounds)
        {
            var queue = new ConcurrentQueue<string>(rounds);
            return (_, _, _) => Task.FromResult(queue.TryDequeue(out var next) ? next : Text("default answer"));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone();
            int number;
            lock (_requests)
            {
                _requests.Add(body);
                number = _requests.Count;
            }

            string response = await respond(number, body, cancellationToken);
            if (response == Reject)
            {
                return new(HttpStatusCode.BadRequest) { Content = new StringContent(TooLongBody, Encoding.UTF8, "application/json") };
            }

            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>
    /// The root's provider: a question fork gets <paramref name="fork"/>'s reply,
    /// every other request the next of <paramref name="rounds"/>.
    /// </summary>
    private static Handler Root(Func<JsonElement, CancellationToken, Task<string>> fork, params string[] rounds)
    {
        var queue = new ConcurrentQueue<string>(rounds);
        return new Handler((_, request, token) => IsFork(request)
            ? fork(request, token)
            : Task.FromResult(queue.TryDequeue(out var next) ? next : Text("default answer")));
    }

    private static Handler Root(string forkReply, params string[] rounds) =>
        Root((_, _) => Task.FromResult(forkReply == Reject ? Reject : Text(forkReply)), rounds);

    private static bool IsFork(JsonElement request) =>
        LastUser(request).StartsWith("<cn-context kind=\"question\">", StringComparison.Ordinal);

    private static string Text(string content) => FakeChatSse.Text(content);

    private static string Call(string name, object arguments, string id) =>
        FakeChatSse.ToolCall(name, arguments, id);

    private static string Batch(params (string Name, object Arguments, string Id)[] calls) =>
        FakeChatSse.ToolCalls(calls);

    private static string Agent(string prompt = "set up the dev server", string id = "spawn", string description = "configure server", string? type = null) =>
        type is null
            ? Call("Agent", new { description, prompt }, id)
            : Call("Agent", new { description, prompt, subagent_type = type }, id);

    private static string Ask(string question = Question, string id = "ask") => Call("RequestInput", new { question }, id);

    private static string[] Contents(JsonElement request, string role) => request.GetProperty("messages").EnumerateArray()
        .Where(m => m.GetProperty("role").GetString() == role).Select(m => m.GetProperty("content").GetString() ?? "").ToArray();

    private static string LastUser(JsonElement request) => Contents(request, "user")[^1];

    private static string ToolResult(JsonElement request, string callId) => request.GetProperty("messages").EnumerateArray()
        .Single(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == callId)
        .GetProperty("content").GetString()!;

    private JsonElement[] Events() => _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();

    private static string Type(JsonElement e) => e.GetProperty("type").GetString()!;

    private string ParentId => Events().First(e => Type(e) == "start").GetProperty("sessionId").GetString()!;

    private string ParentPath => Path.Combine(Sessions, ParentId + ".jsonl");

    private JsonElement[] QuestionLog() => SessionFiles.Lines(Path.Combine(Sessions, ParentId + ".log.jsonl"))
        .Where(l => l.GetProperty("kind").GetString() == "question").ToArray();

    private string ChatPath(string sessionId) => SessionChat.PathFor(SessionChat.FolderFor(Project), sessionId);

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["fork"] = "main's side answer", ["operator"] = "the user's decision", ["default"] = "default", ["none"] = "no answer", ["canceled"] = "canceled"
    };

    /// <summary>The JSON object of a fork request's question block.</summary>
    private static JsonElement QuestionBlock(JsonElement fork)
    {
        string ask = LastUser(fork);
        const string open = "<cn-context kind=\"question\">\n";
        int end = ask.IndexOf("\n</cn-context>\n", StringComparison.Ordinal);
        return JsonDocument.Parse(ask[open.Length..end]).RootElement.Clone();
    }

    /// <summary>The <c>resolved</c> list of a fork request's question block.</summary>
    private static JsonElement[] ResolvedList(JsonElement fork) =>
        QuestionBlock(fork).GetProperty("resolved").EnumerateArray().Select(e => e.Clone()).ToArray();

    /// <summary>The asking agent of a fork request: its question block's top-level <c>agent</c>.</summary>
    private static string Asker(JsonElement fork) => QuestionBlock(fork).GetProperty("agent").GetString()!;

    private static string? Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static void AssertSameToolChoice(JsonElement main, JsonElement fork)
    {
        static string? RawChoice(JsonElement request) => request.TryGetProperty("tool_choice", out var choice) ? choice.GetRawText() : null;

        Assert.Equal(RawChoice(main), RawChoice(fork));
    }

    public static TheoryData<string, string, string, string, string?> Verdicts => new()
    {
        { "ANSWER: use port 8080", "Answered on main's behalf: use port 8080", "answer", "fork", "use port 8080" },
        { "ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 2", "The user cannot be asked; proceed with the default: 9090", "askUser", "default", "9090" },
        { "ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: none", DecideYourself, "askUser", "none", null },
        { "ASK USER: Which port?\n1. 8080\n2. 9090", DecideYourself, "askUser", "none", null },
        { "ASK USER: Which port?\n1. 8080\n2. 9090\nDEFAULT: 7", DecideYourself, "askUser", "none", null },
        { "I would pick 8080.", DecideYourself, "unparsable", "none", null },
        { "ANSWER:", DecideYourself, "unparsable", "none", null },
        { Reject, DecideYourself, "failed", "none", null }
    };

    [Theory]
    [MemberData(nameof(Verdicts))]
    public async Task AChildsQuestion_GetsTheForksVerdictAsItsResult_ContinuesItsRun_AndIsRecorded(
        string forkReply, string expected, string verdict, string source, string? answer)
    {
        var root = Root(forkReply, Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([root, child], jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal(expected, ToolResult(child.Requests[1], "ask"));
        // The child's run continued: its final text is the root's Agent result, which delivers the resolved record.
        string spawn = ToolResult(root.Requests[^1], "spawn");
        Assert.StartsWith("child final\n<cn-context kind=\"chat\">\n", spawn);
        Assert.Contains("\nAgents: main (you, running), agent-1 (idle): configure server\n" + ChatRoom.RecordNote + "\n{\"id\":1,", spawn);
        var block = spawn.Split('\n');
        var delivered = JsonDocument.Parse(Assert.Single(block, l => l.StartsWith("{\"id\":1,", StringComparison.Ordinal))).RootElement;
        Assert.Equal(["id", "ts", "sender", "question", "resolution"], delivered.EnumerateObject().Select(p => p.Name));
        Assert.Equal("agent-1", Field(delivered, "sender"));
        Assert.Equal(Question, Field(delivered, "question"));
        Assert.Equal(source, Field(delivered.GetProperty("resolution"), "source"));
        Assert.Equal(Labels[source], Field(delivered.GetProperty("resolution"), "label"));
        Assert.Equal(answer, Field(delivered.GetProperty("resolution"), "answer"));
        Assert.Single(root.Requests, IsFork);
        Assert.Equal(3, root.Requests.Length);
        // The fork request listed no earlier record.
        Assert.Empty(ResolvedList(root.Requests.Single(IsFork)));

        // The chat file: the record's question line when asked, its resolution line when settled, then main's cursor.
        var chat = SessionFiles.Lines(ChatPath(ParentId)).Where(l => Field(l, "t") != "lifecycle").ToArray();
        Assert.Equal(["header", "question", "resolution", "cursor"], chat.Select(l => l.GetProperty("t").GetString()));
        Assert.Equal(SessionChat.Version, chat[0].GetProperty("version").GetInt32());
        Assert.Equal((1L, "agent-1", Question), (chat[1].GetProperty("id").GetInt64(), Field(chat[1], "sender"), Field(chat[1], "text")));
        Assert.Equal((1L, source, answer), (chat[2].GetProperty("id").GetInt64(), Field(chat[2], "source"), Field(chat[2], "text")));

        var events = Events();
        string childId = ParentId + ".1";
        var asked = Assert.Single(events, e => Type(e) == "questionAsked");
        Assert.Equal(childId, Field(asked, "agentId"));
        Assert.Equal("ask", Field(asked, "callId"));
        Assert.Equal(Question, Field(asked, "question"));
        var resolved = Assert.Single(events, e => Type(e) == "questionResolved");
        Assert.Equal(childId, Field(resolved, "agentId"));
        Assert.Equal("ask", Field(resolved, "callId"));
        Assert.Equal(source, Field(resolved, "source"));
        Assert.Equal(answer, Field(resolved, "answer"));
        var result = Assert.Single(events, e => Type(e) == "toolResult" && Field(e, "id") == "ask");
        Assert.Equal("succeeded", Field(result, "outcome"));

        // Inside the child's call, in order and all with its id: the fork's usage (an error one for a failed request) sits
        // between the question events.
        int call = Array.FindIndex(events, e => Type(e) == "toolCall" && Field(e, "id") == "ask");
        Assert.Equal(["toolCall", "questionAsked", "usage", "questionResolved", "toolResult"], events[call..(call + 5)].Select(Type));
        Assert.All(events[call..(call + 5)], e => Assert.Equal(childId, Field(e, "agentId")));
        Assert.Equal(verdict == "failed" ? "error" : "ok", Field(events[call + 2], "outcome"));
        Assert.Equal("parent-model", Field(events[call + 2], "model"));

        var record = Assert.Single(QuestionLog());
        Assert.Equal(1, record.GetProperty("questionId").GetInt64());
        Assert.Equal("agent-1", Field(record, "agent"));
        Assert.Equal("ask", Field(record, "callId"));
        Assert.Equal(verdict, Field(record, "verdict"));
        Assert.Equal(source, Field(record, "source"));
        // A failed request's error; for a verdict that wants the user, why nobody was asked: this run is one-shot.
        if (verdict == "failed")
            Assert.Contains("maximum context length", Field(record, "detail"));
        else if (verdict == "askUser")
            Assert.Equal("the user cannot be asked: this is a one-shot run", Field(record, "detail"));
        else
            Assert.Null(Field(record, "detail"));
        // The record keeps no question or answer text.
        Assert.DoesNotContain("Which port", record.GetRawText());

        // The fork request's provider record goes to the asking child's log, not main's: main's two requests in the
        // root log; the child's two and the fork in the child's.
        static int Providers(string path) => SessionFiles.Lines(path).Count(l => l.GetProperty("kind").GetString() == "provider");
        Assert.Equal(2, Providers(Path.Combine(Sessions, ParentId + ".log.jsonl")));
        Assert.Equal(3, Providers(Path.Combine(Sessions, ParentId + ".1.log.jsonl")));
    }

    [Fact]
    public async Task TheForkRequest_IsMainsLastRequestPlusOneUserMessage_RunsNoHook_AndLeavesMainsFileAndTranscriptAlone()
    {
        var hooks = new RecordingHooks();
        List<HookMatcherEntry> All() => [new("*", [new(Command: "record")])];
        var settings = Settings(new HookSettings(SessionStart: All(), UserPromptSubmit: All(), PreToolUse: All(), PostToolUse: All(),
            Stop: All(), SubagentStop: All()));
        var root = Root("ANSWER: use port 8080", Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([root, child], jsonLines, settings: settings, hooks: hooks))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        var requests = root.Requests;
        Assert.Equal(3, requests.Length);
        var spawning = requests[0];
        var fork = requests[1];
        Assert.True(IsFork(fork));
        Assert.False(IsFork(spawning));

        // Everything but the last message is main's last request, byte for byte; the tools and model are main's too.
        var mainWire = spawning.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToArray();
        var forkWire = fork.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(mainWire.Length + 1, forkWire.Length);
        Assert.Equal(mainWire, forkWire[..^1].Select(m => m.GetRawText()));
        Assert.Equal(spawning.GetProperty("tools").GetRawText(), fork.GetProperty("tools").GetRawText());
        Assert.Equal(spawning.GetProperty("tools").GetRawText(), child.Requests[0].GetProperty("tools").GetRawText());
        Assert.Contains("\"name\":\"RequestInput\"", fork.GetProperty("tools").GetRawText());
        AssertSameToolChoice(spawning, fork);
        Assert.Equal(spawning.GetProperty("model").GetString(), fork.GetProperty("model").GetString());

        // The last message asks: the asker, its Agent call and the question.
        Assert.Equal("user", forkWire[^1].GetProperty("role").GetString());
        string ask = forkWire[^1].GetProperty("content").GetString()!;
        Assert.StartsWith("<cn-context kind=\"question\">\n{\"agent\":\"agent-1\",\"description\":\"configure server\",\"prompt\":\"set up the dev server\",\"resolved\":[],\"question\":\"" + Question + "\"}\n</cn-context>\n", ask);

        // No hook ran for the fork: the child's PostToolUse for RequestInput follows its PreToolUse at once.
        var recorded = hooks.Events;
        int pre = Array.IndexOf(recorded, "PreToolUse RequestInput");
        Assert.True(pre >= 0, string.Join(", ", recorded));
        Assert.Equal("PostToolUse RequestInput", recorded[pre + 1]);
        Assert.Contains("PreToolUse Agent", recorded);
        Assert.Contains("SubagentStop", recorded);

        // Main's session file has no line of the fork exchange, and its transcript none either: the question and answer
        // reach it only as the chat record its Agent result delivers.
        string mainFile = LockedFile.Read(ParentPath);
        Assert.DoesNotContain("Your sub-agent", mainFile);
        Assert.DoesNotContain("ANSWER: use port 8080", mainFile);
        Assert.Single(mainFile.Split("dev server use").Skip(1));
        var transcript = SessionFiles.Transcript(ParentPath);
        Assert.Equal(4, transcript.Count);
        Assert.DoesNotContain(transcript, m => m.Text.Contains("Your sub-agent", StringComparison.Ordinal));
        Assert.StartsWith("child final\n<cn-context kind=\"chat\">", ToolResult(root.Requests[^1], "spawn"));
    }

    [Fact]
    public async Task AfterARoundWithReasoning_TheForkRequestIsStillMainsLastRequestPlusOneUserMessage_EvenForAChildOnAnotherModel()
    {
        // Main reads first, with reasoning, then delegates to a child on another profile; the fork keeps main's reasoning
        // as main's own provider sent it, not as the child's origin would.
        var settings = new Settings(
            DefaultProfile: "parent", Profiles: [
                new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm"),
                new("other", Model: "other-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm")
            ],
            Jev: new JevSettings(ApiKey: ""));
        string reading = JsonSerializer.Serialize(new { choices = new[] { new { delta = new
        {
            content = "Looking first.", reasoning_content = "I should list the files.",
            tool_calls = new[] { new { index = 0, id = "glob", type = "function", function = new { name = "Glob", arguments = "{\"pattern\":\"*\"}" } } }
        } } } }, TestJson.Options);
        string spawn = Call("Agent", new { description = "configure server", prompt = "set up the dev server", model = "other" }, "spawn");
        var root = Root("ANSWER: use port 8080", reading, spawn, Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([root, child], jsonLines, settings: settings))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        var requests = root.Requests;
        Assert.Equal(4, requests.Length);
        var last = requests[1];
        var fork = requests[2];
        Assert.True(IsFork(fork));
        Assert.Equal("other-model", child.Requests[0].GetProperty("model").GetString());
        Assert.Contains("I should list the files.", last.GetProperty("messages").GetRawText());

        var mainWire = last.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToArray();
        var forkWire = fork.GetProperty("messages").EnumerateArray().Select(m => m.GetRawText()).ToArray();
        Assert.Equal(mainWire, forkWire[..^1]);
        Assert.Equal(last.GetProperty("tools").GetRawText(), fork.GetProperty("tools").GetRawText());
        AssertSameToolChoice(last, fork);
        Assert.Equal("parent-model", fork.GetProperty("model").GetString());
        Assert.Equal("Answered on main's behalf: use port 8080", ToolResult(child.Requests[1], "ask"));
    }

    [Fact]
    public async Task TheRootsCall_IsBlockedByTheGate_AndSendsNoForkRequest()
    {
        var root = Root("ANSWER: never", Ask(), Text("root answer"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([root], jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal(2, root.Requests.Length);
        Assert.DoesNotContain(root.Requests, IsFork);
        Assert.Equal("tool call blocked: only sub-agents can call RequestInput; ask the user in your final answer instead",
            ToolResult(root.Requests[1], "ask"));
        var events = Events();
        Assert.Equal("blockedByGate", Field(Assert.Single(events, e => Type(e) == "toolResult" && Field(e, "id") == "ask"), "outcome"));
        Assert.DoesNotContain(events, e => Type(e) is "questionAsked" or "questionResolved");
        Assert.Empty(QuestionLog());
    }

    [Fact]
    public async Task ATypedChildWhoseToolsLeaveItOut_MayStillAsk()
    {
        string directory = Directory.CreateDirectory(Path.Combine(Project, ".agents", "agents")).FullName;
        File.WriteAllText(Path.Combine(directory, "reader.md"), "---\nname: reader\ndescription: Reads only\ntools: [Read]\n---\nREADER BODY");
        var root = Root("ANSWER: use port 8080", Agent(type: "reader"), Text("root answer"));
        var child = new Handler(Call("Glob", new { pattern = "*" }, "glob"), Ask(), Text("child final"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([root, child], jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.StartsWith("tool call blocked: tool 'Glob' is not allowed by the agent type", ToolResult(child.Requests[1], "glob"));
        Assert.Equal("Answered on main's behalf: use port 8080", ToolResult(child.Requests[2], "ask"));
        Assert.Contains("READER BODY", child.Requests[0].GetRawText());
    }

    [Theory]
    [InlineData(" \n ", "error: RequestInput question must be nonempty")]
    [InlineData("", "error: invalid arguments for RequestInput: /question: Value should be at least 1 characters")]
    public async Task ABlankQuestion_IsAnError_AndAsksNobody(string question, string expected)
    {
        var root = Root("ANSWER: never", Agent(), Text("root answer"));
        var child = new Handler(Ask(question), Text("child final"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([root, child], jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal(expected, ToolResult(child.Requests[1], "ask"));
        Assert.DoesNotContain(root.Requests, IsFork);
        Assert.DoesNotContain(Events(), e => Type(e) is "questionAsked" or "questionResolved");
        Assert.Empty(QuestionLog());
    }

    [Fact]
    public async Task ForkReturningTextAndAToolCall_NeitherRunsTheToolNorAcceptsTheText()
    {
        var response = FakeChatSse.ToolCall("ChatPost", new { text = "unexpected post" }, "fork-call", content: "ANSWER: use port 8080");
        var root = Root((_, _) => Task.FromResult(response), Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        await using (var repl = await CreateAsync([root, child], new JsonLinesOutput(_stdout)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal(DecideYourself, ToolResult(child.Requests[1], "ask"));
        Assert.Equal("none", Field(Assert.Single(Events(), e => Type(e) == "questionResolved"), "source"));
        Assert.DoesNotContain(Events(), e => Field(e, "id") == "fork-call");
        Assert.DoesNotContain(SessionFiles.Lines(ChatPath(ParentId)), line => Field(line, "t") == "msg");
        Assert.Equal(3, root.Requests.Length);
    }

    [Fact]
    public async Task CtrlC_DuringTheForkRequest_CancelsTheCall_AndRecordsTheQuestionAsCanceled()
    {
        var forkEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = Root(async (_, token) =>
        {
            forkEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Text("ANSWER: never");
        }, Agent(), Text("MUST NOT LEAK"));
        var child = new Handler(Ask(), Text("MUST NOT LEAK"));
        var jsonLines = new JsonLinesOutput(_stdout);
        using var terminal = new OneShotTerminal(_stdout, _stderr, onExit: _ => { }, jsonLines: jsonLines);
        await using (var repl = await CreateAsync([root, child], jsonLines, terminal))
        {
            var running = repl.RunOneShotAsync("go");
            await forkEntered.Task.WaitAsync(Wait);
            terminal.HandleCancelKey();
            Assert.Equal(1, await running.WaitAsync(Wait));
        }

        // The child's call returned error: canceled, and its run ended there.
        Assert.Single(child.Requests);
        var results = SessionFiles.Transcript(Path.Combine(Sessions, ParentId + ".1.jsonl"))
            .SelectMany(m => m.Contents).OfType<Microsoft.Extensions.AI.FunctionResultContent>().ToArray();
        Assert.Equal("error: canceled", Assert.Single(results).Result?.ToString());

        var events = Events();
        var resolved = Assert.Single(events, e => Type(e) == "questionResolved");
        Assert.Equal("canceled", Field(resolved, "source"));
        Assert.Equal(JsonValueKind.Null, resolved.GetProperty("answer").ValueKind);
        Assert.Equal("failed", Field(Assert.Single(events, e => Type(e) == "toolResult" && Field(e, "id") == "ask"), "outcome"));
        var record = Assert.Single(QuestionLog());
        Assert.Equal("canceled", Field(record, "source"));
        Assert.Null(Field(record, "verdict"));
        Assert.Equal(1, record.GetProperty("questionId").GetInt64());
        Assert.DoesNotContain(events, e => e.GetRawText().Contains("MUST NOT LEAK", StringComparison.Ordinal));
        var chat = SessionFiles.Lines(ChatPath(ParentId)).Where(l => l.GetProperty("t").GetString() == "resolution").ToArray();
        Assert.Equal("canceled", Field(Assert.Single(chat), "source"));
        Assert.Equal(JsonValueKind.Null, chat[0].GetProperty("text").ValueKind);
    }

    [Fact]
    public async Task CtrlC_WhileASecondQuestionWaitsItsTurn_CancelsBoth_AndTheWaitingOneNeverReachesTheFork()
    {
        var forkEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = Root(async (_, token) =>
        {
            forkEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Text("ANSWER: never");
        }, Batch(("Agent", new { description = "a", prompt = "task-a" }, "spawn-a"), ("Agent", new { description = "b", prompt = "task-b" }, "spawn-b")),
            Text("MUST NOT LEAK"));
        var first = new Handler(Ask(), Text("MUST NOT LEAK"));
        var second = new Handler(Ask(), Text("MUST NOT LEAK"));
        var jsonLines = new JsonLinesOutput(_stdout);
        using var terminal = new OneShotTerminal(_stdout, _stderr, onExit: _ => { }, jsonLines: jsonLines);
        await using (var repl = await CreateAsync([root, first, second], jsonLines, terminal))
        {
            var running = repl.RunOneShotAsync("go");
            await forkEntered.Task.WaitAsync(Wait);
            await _stdout.BothAsked.WaitAsync(Wait);
            terminal.HandleCancelKey();
            Assert.Equal(1, await running.WaitAsync(Wait));
        }

        // Only the first question reached the fork; the second was canceled while it waited for its turn.
        Assert.Single(root.Requests, IsFork);
        foreach (var n in new[] { 1, 2 })
        {
            var results = SessionFiles.Transcript(Path.Combine(Sessions, $"{ParentId}.{n}.jsonl"))
                .SelectMany(m => m.Contents).OfType<Microsoft.Extensions.AI.FunctionResultContent>().ToArray();
            // The other child's record, resolved as canceled, may come with it.
            Assert.StartsWith("error: canceled", Assert.Single(results).Result?.ToString());
        }

        var resolved = Events().Where(e => Type(e) == "questionResolved").ToArray();
        Assert.Equal(2, resolved.Length);
        Assert.All(resolved, e => Assert.Equal("canceled", Field(e, "source")));
        var records = QuestionLog();
        Assert.Equal(2, records.Length);
        Assert.All(records, r =>
        {
            Assert.Equal("canceled", Field(r, "source"));
            Assert.Equal(JsonValueKind.Null, r.GetProperty("verdict").ValueKind);
        });
        // Both records were resolved as canceled, the waiting one too.
        var resolutions = SessionFiles.Lines(ChatPath(ParentId)).Where(l => l.GetProperty("t").GetString() == "resolution").ToArray();
        Assert.Equal([1L, 2L], resolutions.Select(l => l.GetProperty("id").GetInt64()).Order());
        Assert.All(resolutions, l => Assert.Equal("canceled", Field(l, "source")));
    }

    [Fact]
    public async Task TwoChildrenAskingAtOnce_AreAnsweredOneForkRequestAtATime()
    {
        int inFlight = 0, most = 0;
        var root = Root(async (request, token) =>
        {
            int now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref most, now);
            try
            {
                // The first fork request is still in flight when the other child asks.
                await _stdout.BothAsked.WaitAsync(Wait, token);
                await Task.Delay(50, token);
                // The asker is the block's top-level agent: the second request's resolved list names the other one too.
                return Text("ANSWER: for " + (Asker(request) == "agent-1" ? "one" : "two"));
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }, Batch(("Agent", new { description = "a", prompt = "task-a" }, "spawn-a"), ("Agent", new { description = "b", prompt = "task-b" }, "spawn-b")),
            Text("root answer"));

        // Both children ask once both have started, so the two calls overlap.
        var started = new CountdownEvent(2);
        async Task<string> Child(int number, JsonElement request, CancellationToken token)
        {
            if (number > 1) return Text("done");
            started.Signal();
            await Task.Run(() => started.Wait(Wait, token), token);
            return Ask();
        }

        var first = new Handler(Child);
        var second = new Handler(Child);
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([root, first, second], jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal(1, most);
        Assert.Equal(2, root.Requests.Count(IsFork));
        // Whichever fork request ran second lists the first's resolved record; the first lists none.
        var forks = root.Requests.Where(IsFork).ToArray();
        Assert.Empty(ResolvedList(forks[0]));
        var earlier = Assert.Single(ResolvedList(forks[1]));
        string firstAgent = Asker(forks[0]);
        Assert.Equal(firstAgent == "agent-1" ? "agent-2" : "agent-1", Asker(forks[1]));
        Assert.Equal(firstAgent, Field(earlier, "agent"));
        Assert.Equal("fork", Field(earlier, "source"));
        Assert.Equal("main's side answer", Field(earlier, "label"));
        Assert.Equal("for " + (firstAgent == "agent-1" ? "one" : "two"), Field(earlier, "answer"));
        Assert.Equal(Question, Field(earlier, "question"));
        // The child answered second gets the other's resolved record with its answer, at that boundary.
        string[] answers = [ToolResult(first.Requests[1], "ask"), ToolResult(second.Requests[1], "ask")];
        Assert.Equal(["Answered on main's behalf: for one", "Answered on main's behalf: for two"], answers.Select(a => a.Split('\n')[0]).Order());
        var types = Events().Select(Type).Where(t => t.StartsWith("question", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["questionAsked", "questionAsked", "questionResolved", "questionResolved"], types);
        Assert.Equal(2, QuestionLog().Length);
    }

    [Fact]
    public async Task MainsNextPost_IsNumberedAfterTheRecord()
    {
        var root = Root("ANSWER: use port 8080", Agent(), Call("ChatPost", new { text = "noted" }, "post"), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([root, child], jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal("posted message #2 as main; it is stored, not yet read.", ToolResult(root.Requests[^1], "post"));
        Assert.Equal(["header", "lifecycle", "question", "resolution", "lifecycle", "cursor", "msg"],
            SessionFiles.Lines(ChatPath(ParentId)).Select(l => l.GetProperty("t").GetString()));
    }

    [Fact]
    public async Task ARecordThatCannotBeStored_LeavesTheQuestionsResultAlone_AndLogsAWriteFailure()
    {
        // A file where the chat folder should be: no chat file can be created.
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(SessionChat.FolderFor(Project), "not a folder");
        var root = Root("ANSWER: use port 8080", Agent(), Text("root answer"));
        var child = new Handler(Ask(), Text("child final"));
        var jsonLines = new JsonLinesOutput(_stdout);
        await using (var repl = await CreateAsync([root, child], jsonLines))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("go").WaitAsync(Wait));
        }

        Assert.Equal("Answered on main's behalf: use port 8080", ToolResult(child.Requests[1], "ask"));
        // No record, so main's Agent result delivers nothing.
        Assert.Equal("child final", ToolResult(root.Requests[^1], "spawn"));
        var record = Assert.Single(QuestionLog());
        Assert.Equal(JsonValueKind.Null, record.GetProperty("questionId").ValueKind);
        Assert.Equal("fork", Field(record, "source"));
        var chat = SessionFiles.Lines(Path.Combine(Sessions, ParentId + ".log.jsonl")).Where(l => l.GetProperty("kind").GetString() == "chat").ToArray();
        var failed = Assert.Single(chat, l => Field(l, "event") == "writeFailed");
        Assert.Equal("agent-1", Field(failed, "agent"));
        Assert.StartsWith("error: cannot save the question record: ", Field(failed, "detail"));
        Assert.Equal("fork", Field(Events().Single(e => Type(e) == "questionResolved"), "source"));
    }

    [Fact]
    public async Task ForkRequests_AfterHandoffAndResume_ListTheEarlierRecord_AndAfterClear_None()
    {
        var first = Root("ANSWER: use port 8080", Agent(), Text("first done"), Text("## Notes\nnothing"));
        var firstChild = new Handler(Ask(), Text("child final"));
        var handedOff = Root("ANSWER: use port 8080 again", Agent(id: "spawn-2"), Text("fresh done"));
        var handedOffChild = new Handler(Ask(), Text("child 2 final"));
        var cleared = Root("ANSWER: decided anew", Agent(id: "spawn-3"), Text("cleared done"));
        var clearedChild = new Handler(Ask(), Text("child 3 final"));
        var resumed = Root("ANSWER: from the record", Agent(id: "spawn-4"), Text("resumed done"));
        var resumedChild = new Handler(Ask(), Text("child 4 final"));
        string? oldId = null;
        var input = new LineInput("delegate", () =>
        {
            oldId = SessionFiles.IdOf(SessionFiles.Single(Sessions));
            return "/handoff";
        }, "y", "delegate again", "/clear", "delegate third", () => "/resume " + oldId, "delegate fourth");
        var terminal = new ConsoleTerminal(input, _stdout, _stderr, onExit: _ => { }, width: 200);
        await using (var repl = await CreateAsync([first, firstChild, handedOff, handedOffChild, cleared, clearedChild, resumed, resumedChild], null, terminal))
        {
            Assert.Equal(0, await repl.RunAsync().WaitAsync(Wait));
        }

        static JsonElement AskingFork(Handler handler) => handler.Requests.Single(IsFork);
        Assert.Empty(ResolvedList(AskingFork(first)));
        // The handed-off session's chat carries the record; its new child is agent-2.
        var carried = Assert.Single(ResolvedList(AskingFork(handedOff)));
        Assert.Equal(1, carried.GetProperty("id").GetInt64());
        Assert.Equal(("agent-1", Question, "fork", "main's side answer", "use port 8080"),
            (Field(carried, "agent"), Field(carried, "question"), Field(carried, "source"), Field(carried, "label"), Field(carried, "answer")));
        Assert.Equal("agent-2", Asker(AskingFork(handedOff)));
        Assert.Contains("When one of those resolutions settles this question, answer with it.", LastUser(AskingFork(handedOff)));
        // /clear's fresh session decides anew.
        Assert.Empty(ResolvedList(AskingFork(cleared)));
        // The resumed old session has its own record back, and none of the handed-off session's.
        var restored = Assert.Single(ResolvedList(AskingFork(resumed)));
        Assert.Equal((1L, "use port 8080"), (restored.GetProperty("id").GetInt64(), Field(restored, "answer")));
    }

    /// <summary>Typed lines: each a string or a function that gives it when it is read.</summary>
    private sealed class LineInput(params object[] lines) : TextReader
    {
        private readonly Queue<object> _lines = new(lines);

        public override string? ReadLine() => _lines.TryDequeue(out var line) ? line as string ?? ((Func<string>)line)() : null;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    /// <summary>Records each hook as its event name, followed by the tool name for a tool event.</summary>
    private sealed class RecordingHooks : IHookProcessExecutor
    {
        private readonly List<string> _events = [];

        public string[] Events
        {
            get
            {
                lock (_events) return _events.ToArray();
            }
        }

        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            var payload = JsonDocument.Parse(stdinPayload).RootElement;
            string name = payload.GetProperty("hook_event_name").GetString()!;
            if (payload.TryGetProperty("tool_name", out var tool) && tool.ValueKind == JsonValueKind.String)
                name += " " + tool.GetString();
            lock (_events) _events.Add(name);
            return Task.FromResult(new HookProcessOutput(0, "{}", "", false, TimeSpan.Zero));
        }
    }

    /// <summary>
    /// The jsonl stdout, safe to read while children write to it: <see cref="BothAsked"/> completes once two
    /// <c>questionAsked</c> events were written.
    /// </summary>
    private sealed class EventWriter : StringWriter
    {
        private readonly TaskCompletionSource _bothAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _lock = new();
        private int _asked;

        public Task BothAsked => _bothAsked.Task;

        public override void Write(string? value)
        {
            lock (_lock)
            {
                base.Write(value);
            }

            if (value is not null && value.Contains("\"type\":\"questionAsked\"", StringComparison.Ordinal) && Interlocked.Increment(ref _asked) == 2)
                _bothAsked.TrySetResult();
        }

        public override void Write(char value)
        {
            lock (_lock) base.Write(value);
        }

        public override string ToString()
        {
            lock (_lock) return base.ToString();
        }
    }
}
