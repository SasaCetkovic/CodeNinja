using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// A sub-agent's question in a one-shot <c>--output-format jsonl</c> run through <see cref="ProgramHarness"/>, with one
/// scripted client for the root, the child and the fork: the fork keeps main's tools, tool choice and system message,
/// its events sit inside the child's <c>RequestInput</c> call, and the session log records it. The
/// question is a record in the session chat's version-2 file that main gets in its <c>Agent</c> result and that a fork
/// in the resumed session lists; a resumed version-1 chat file still loads, its bytes kept. A question the fork wants the
/// user to answer gets the default, since a one-shot run asks nobody, with one <c>startup-note</c> saying so.
/// </summary>
[Collection("SequentialCli")]
public sealed class CommandLineQuestionTests : IDisposable
{
    private const string Question = "Which port should the dev server use?";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cn-cli-question-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _stateHome;
    private readonly string? _originalProjectRoot = Environment.GetEnvironmentVariable("CODENINJA_PROJECT_ROOT");

    public CommandLineQuestionTests()
    {
        _projectRoot = Path.Combine(_root, "project");
        _stateHome = Path.Combine(_root, "state");
        Directory.CreateDirectory(Path.Combine(_projectRoot, ".codeninja"));
        File.WriteAllText(Path.Combine(_projectRoot, ".codeninja", "settings.json"), JsonSerializer.Serialize(new
        {
            defaultProfile = "t",
            providers = new { t = new { endpoint = "https://t.example.com", apiKey = "k" } },
            profiles = new[] { new { name = "t", type = "main", provider = "t", model = "tm" } },
            // Hermetic: no Jev requests even when TYPESAFE_API_KEY is set.
            jev = new { apiKey = "" }
        }, TestJson.Options));
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _projectRoot);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", _originalProjectRoot);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task AChildsQuestion_IsAnsweredByMainsFork_InsideTheChildsCall_AndLogged()
    {
        var client = new ScriptedClient();

        var run = await ProgramHarness.RunAsync(["-p", "go", "--output-format", "jsonl"], clientFactory: _ => client, stateHome: _stateHome);

        Assert.True(run.ExitCode == 0, run.Stderr);

        // Match main's tool choice, ordered schemas and system message.
        var fork = Assert.Single(client.Requests, r => IsFork(r.Messages));
        var rootFirst = client.Requests[0];
        Assert.Equal(rootFirst.Options!.ToolMode, fork.Options!.ToolMode);
        static string[] Tools(ChatOptions? options) =>
            options!.Tools!.OfType<AIFunctionDeclaration>().Select(t => t.Name + " " + t.JsonSchema.GetRawText()).ToArray();
        Assert.Equal(Tools(rootFirst.Options), Tools(fork.Options));
        Assert.Contains(Tools(fork.Options), t => t.StartsWith("RequestInput ", StringComparison.Ordinal));
        Assert.Equal(ChatRole.System, fork.Messages[0].Role);
        Assert.Equal(rootFirst.Messages[0].Text, fork.Messages[0].Text);
        // Every message but the last is main's last request's (the spawning one here): its stable prefix and history.
        static string[] Wire(IEnumerable<ChatMessage> messages) => messages.Select(m => m.Role + ": " + m.Text).ToArray();
        Assert.Equal(Wire(rootFirst.Messages), Wire(fork.Messages.Take(fork.Messages.Count - 1)));
        Assert.Equal(ChatRole.User, fork.Messages[^1].Role);
        Assert.Contains(Question, fork.Messages[^1].Text);

        var events = run.Stdout[..^1].Split('\n').Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        string sessionId = events[0].GetProperty("sessionId").GetString()!;
        string childId = sessionId + ".1";
        int call = Array.FindIndex(events, e => Type(e) == "toolCall" && Field(e, "name") == "RequestInput");
        Assert.True(call > 0, run.Stdout);
        Assert.Equal(childId, Field(events[call], "agentId"));
        string callId = Field(events[call], "id")!;

        Assert.Equal(["toolCall", "questionAsked", "usage", "questionResolved", "toolResult"], events[call..(call + 5)].Select(Type));
        Assert.Equal("questionFork", Field(events[call + 2], "purpose"));
        var ledger = SessionFiles.Lines(Path.Combine(SessionPaths.GetSessionFolder(_projectRoot, _stateHome), sessionId + ".usage"));
        Assert.Equal(client.Requests.Length, ledger.Count);
        var chargedFork = Assert.Single(ledger, line => Field(line, "purpose") == "questionFork");
        Assert.Equal(childId, Field(chargedFork, "agentId"));
        Assert.Equal(Field(events[call + 2], "requestId"), Field(chargedFork, "requestId"));
        Assert.All(events[call..(call + 5)], e => Assert.Equal(childId, Field(e, "agentId")));
        Assert.Equal(callId, Field(events[call + 1], "callId"));
        Assert.Equal(Question, Field(events[call + 1], "question"));
        Assert.Equal("fork", Field(events[call + 3], "source"));
        Assert.Equal("use port 8080", Field(events[call + 3], "answer"));
        Assert.Equal(callId, Field(events[call + 4], "id"));
        Assert.Equal("Answered on main's behalf: use port 8080", Field(events[call + 4], "result"));
        Assert.Equal("result", Type(events[^1]));
        Assert.Equal("root final", Field(events[^1], "text"));
        Assert.StartsWith("child final\n<cn-context kind=\"chat\">", client.ToolResult("spawn"));

        // The root's Agent result delivers the record, labelled, after the note line.
        var spawn = Assert.Single(events, e => Type(e) == "toolResult" && Field(e, "id") == "spawn" && !e.TryGetProperty("agentId", out _));
        string spawnResult = Field(spawn, "result")!;
        Assert.Contains("\n" + ChatRoom.RecordNote + "\n", spawnResult);
        var delivered = JsonDocument.Parse(spawnResult.Split('\n').Single(l => l.StartsWith("{\"id\":1,", StringComparison.Ordinal))).RootElement;
        Assert.Equal(Question, Field(delivered, "question"));
        Assert.Equal("main's side answer", Field(delivered.GetProperty("resolution"), "label"));
        Assert.Equal("use port 8080", Field(delivered.GetProperty("resolution"), "answer"));

        // The chat file: the header, the record's question line and its resolution line.
        var chat = SessionFiles.Lines(SessionChat.PathFor(SessionChat.FolderFor(_projectRoot), sessionId)).Where(l => Field(l, "t") != "lifecycle").ToArray();
        Assert.Equal(SessionChat.Version, chat[0].GetProperty("version").GetInt32());
        Assert.Equal(["header", "question", "resolution"], chat.Select(l => l.GetProperty("t").GetString()).Take(3));
        Assert.Equal(Question, Field(chat[1], "text"));
        Assert.Equal(("fork", "use port 8080"), (Field(chat[2], "source"), Field(chat[2], "text")));

        string log = Path.Combine(SessionPaths.GetSessionFolder(_projectRoot, _stateHome), sessionId + ".log.jsonl");
        var record = Assert.Single(SessionFiles.Lines(log), l => l.GetProperty("kind").GetString() == "question");
        Assert.Equal(1, record.GetProperty("questionId").GetInt64());
        Assert.Equal("agent-1", Field(record, "agent"));
        Assert.Equal(callId, Field(record, "callId"));
        Assert.Equal("answer", Field(record, "verdict"));
        Assert.Equal("fork", Field(record, "source"));
    }

    [Fact]
    public async Task InAOneShotRun_QuestionsForTheUser_GetTheDefault_LogOneStartupNote_AndRecordWhy()
    {
        var client = new ScriptedClient("ASK USER: " + Question + "\n1. 8080\n2. 9090\nDEFAULT: 2", asks: 2);

        var run = await ProgramHarness.RunAsync(["-p", "go", "--output-format", "jsonl"], clientFactory: _ => client, stateHome: _stateHome);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("The user cannot be asked; proceed with the default: 9090", client.ToolResult("ask-1"));
        Assert.StartsWith("The user cannot be asked; proceed with the default: 9090", client.ToolResult("ask-2"));
        Assert.DoesNotContain("answer in its pane", run.Stderr);

        var events = run.Stdout[..^1].Split('\n').Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        Assert.Equal(["default", "default"], events.Where(e => Type(e) == "questionResolved").Select(e => Field(e, "source")));
        string sessionId = events[0].GetProperty("sessionId").GetString()!;
        string log = Path.Combine(SessionPaths.GetSessionFolder(_projectRoot, _stateHome), sessionId + ".log.jsonl");
        var records = SessionFiles.Lines(log).Where(l => l.GetProperty("kind").GetString() == "question").ToArray();
        Assert.Equal(2, records.Length);
        Assert.All(records, r => Assert.Equal(("askUser", "default", "the user cannot be asked: this is a one-shot run"),
            (Field(r, "verdict"), Field(r, "source"), Field(r, "detail"))));
        var note = Assert.Single(SessionFiles.Lines(log), l => l.GetProperty("kind").GetString() == "startup-note" &&
                                                               Field(l, "message")!.Contains("sub-agent question", StringComparison.Ordinal));
        Assert.Equal("a sub-agent question needs the user, but this is a one-shot run, so the fork's recommended default stands, or the sub-agent decides itself",
            Field(note, "message"));
    }

    /// <summary>
    /// A one-shot run asks nobody, so neither question decision point runs, even with Jev on (a user opt-in with no key,
    /// which a skill's <c>skill.hint</c> decision shows as <c>no-key</c>): no <c>input.escalate</c> record, and the jsonl
    /// events and results are those of a run without Jev.
    /// </summary>
    [Fact]
    public async Task InAOneShotRun_WithJevOn_TheQuestionDecisionPointsDoNotRun()
    {
        string userRoot = Path.Combine(_root, "user");
        Directory.CreateDirectory(Path.Combine(userRoot, "config", "codeninja"));
        File.WriteAllText(Path.Combine(userRoot, "config", "codeninja", "settings.json"), """{ "jev": { "enabled": true, "apiKey": "" } }""");
        string skill = Path.Combine(_projectRoot, ".agents", "skills", "ports");
        Directory.CreateDirectory(skill);
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: ports\ndescription: Picks dev server ports.\n---\nBODY");
        var client = new ScriptedClient("ASK USER: " + Question + "\n1. 8080\n2. 9090\nDEFAULT: 2");

        var run = await ProgramHarness.RunAsync(["-p", "go", "--output-format", "jsonl"], clientFactory: _ => client, userRoot: userRoot, stateHome: _stateHome);

        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal("The user cannot be asked; proceed with the default: 9090", client.ToolResult("ask"));
        var events = run.Stdout[..^1].Split('\n').Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();
        var resolved = Assert.Single(events, e => Type(e) == "questionResolved");
        Assert.Equal(("default", "9090"), (Field(resolved, "source"), Field(resolved, "answer")));
        string folder = SessionPaths.GetSessionFolder(_projectRoot, _stateHome);
        var jev = Directory.GetFiles(folder, "*.log.jsonl").SelectMany(SessionFiles.Lines).Where(l => l.GetProperty("kind").GetString() == "jev").ToArray();
        Assert.Contains(jev, l => Field(l, "point") == "skill.hint" && Field(l, "fallbackReason") == "no-key");
        Assert.DoesNotContain(jev, l => Field(l, "point") is "input.escalate" or "input.reply");
        string sessionId = events[0].GetProperty("sessionId").GetString()!;
        var record = Assert.Single(SessionFiles.Lines(Path.Combine(folder, sessionId + ".log.jsonl")), l => l.GetProperty("kind").GetString() == "question");
        Assert.Equal(JsonValueKind.Null, record.GetProperty("escalate").ValueKind);
        Assert.Equal(JsonValueKind.Null, record.GetProperty("followUps").ValueKind);
    }

    [Fact]
    public async Task AfterResume_TheSameQuestionsForkRequest_ListsTheEarlierRecord()
    {
        var first = await ProgramHarness.RunAsync(["-p", "go", "--output-format", "jsonl"], clientFactory: _ => new ScriptedClient(), stateHome: _stateHome);
        Assert.True(first.ExitCode == 0, first.Stderr);
        string id = SessionFiles.IdOf(SessionFiles.Single(SessionPaths.GetSessionFolder(_projectRoot, _stateHome)));

        var client = new ScriptedClient();
        var second = await ProgramHarness.RunAsync(["--resume", id], typedLines: ["delegate again"], clientFactory: _ => client, stateHome: _stateHome);

        Assert.True(second.ExitCode == 0, second.Stderr);
        var fork = Assert.Single(client.Requests, r => IsFork(r.Messages));
        string ask = fork.Messages[^1].Text;
        int end = ask.IndexOf("\n</cn-context>\n", StringComparison.Ordinal);
        var block = JsonDocument.Parse(ask["<cn-context kind=\"question\">\n".Length..end]).RootElement;
        var earlier = Assert.Single(block.GetProperty("resolved").EnumerateArray());
        Assert.Equal(1, earlier.GetProperty("id").GetInt64());
        Assert.Equal(("agent-1", Question, "fork", "main's side answer", "use port 8080"),
            (Field(earlier, "agent"), Field(earlier, "question"), Field(earlier, "source"), Field(earlier, "label"), Field(earlier, "answer")));
        Assert.Equal(Question, Field(block, "question"));
    }

    [Fact]
    public async Task AResumedVersion1ChatFile_LoadsItsMessages_AndKeepsItsBytes()
    {
        var first = await ProgramHarness.RunAsync(["-p", "go", "--output-format", "jsonl"], clientFactory: _ => new ScriptedClient(), stateHome: _stateHome);
        Assert.True(first.ExitCode == 0, first.Stderr);
        string id = SessionFiles.IdOf(SessionFiles.Single(SessionPaths.GetSessionFolder(_projectRoot, _stateHome)));
        string path = SessionChat.PathFor(SessionChat.FolderFor(_projectRoot), id);
        byte[] fixture = Encoding.UTF8.GetBytes(
            "{\"t\":\"header\",\"ts\":\"2026-10-21T10:40:00.000Z\",\"schema\":\"codeninja.chat\",\"version\":1,\"sessionId\":\"" + id + "\"}\n" +
            "{\"t\":\"msg\",\"ts\":\"2026-10-21T10:41:00.000Z\",\"sessionId\":\"" + id + "\",\"id\":1,\"sender\":\"agent-1\",\"text\":\"old one\",\"mentions\":[]}\n" +
            "{\"t\":\"cursor\",\"ts\":\"2026-10-21T10:41:30.000Z\",\"agent\":\"main\",\"id\":1}\n" +
            "{\"t\":\"msg\",\"ts\":\"2026-10-21T10:42:00.000Z\",\"sessionId\":\"" + id + "\",\"id\":2,\"sender\":\"operator\",\"text\":\"old two\",\"mentions\":[]}\n");
        File.WriteAllBytes(path, fixture);

        var reader = new ReadingClient();
        var second = await ProgramHarness.RunAsync(["--resume", id], typedLines: ["read it"], clientFactory: _ => reader, stateHome: _stateHome);

        Assert.True(second.ExitCode == 0, second.Stderr);
        string read = reader.ReadResult!;
        Assert.StartsWith("Agents: main (you, running)\n{\"id\":1,", read);
        Assert.Equal([1L, 2L], read.Split('\n').Skip(1).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("id").GetInt64()));
        Assert.Contains("\"sender\":\"operator\",\"mentions\":[],\"text\":\"old two\"", read);
        byte[] after = File.ReadAllBytes(path);
        Assert.Equal(fixture, after[..fixture.Length]);
    }

    private static string Type(JsonElement e) => e.GetProperty("type").GetString()!;

    private static string? Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A child's request: its system message holds the default sub-agent prompt.</summary>
    private static bool IsChild(IReadOnlyList<ChatMessage> messages) =>
        messages[0].Text.Contains("You are a fresh sub-agent", StringComparison.Ordinal);

    private static bool IsFork(IReadOnlyList<ChatMessage> messages) =>
        messages[^1].Role == ChatRole.User && messages[^1].Text.StartsWith("<cn-context kind=\"question\">", StringComparison.Ordinal);

    private sealed record Request(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options);

    /// <summary>
    /// The root delegates and then answers; the child asks (<c>ask</c>, or <c>ask-1</c>, <c>ask-2</c>, … when it asks
    /// more than once) and then answers; the fork replies <c>forkReply</c>. Every request and every tool result is kept.
    /// </summary>
    private sealed class ScriptedClient(string forkReply = "ANSWER: use port 8080", int asks = 1) : IChatClient
    {
        private readonly List<Request> _requests = [];
        private readonly Dictionary<string, string> _results = new(StringComparer.Ordinal);

        public Request[] Requests
        {
            get
            {
                lock (_requests) return _requests.ToArray();
            }
        }

        public string ToolResult(string callId)
        {
            lock (_results) return _results[callId];
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            lock (_requests) _requests.Add(new Request(list, options));
            lock (_results)
            {
                foreach (var result in list.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
                    _results[result.CallId] = result.Result?.ToString() ?? "";
            }

            await Task.Yield();
            // A resumed root's history holds earlier tool results: only the last message tells a typed line from a result.
            bool answered = list[^1].Role == ChatRole.Tool;
            int asked = list.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count(r => r.CallId.StartsWith("ask", StringComparison.Ordinal));
            object step = IsFork(list)
                ? forkReply
                : (IsChild(list), answered) switch
                {
                    (false, false) => new FunctionCallContent("spawn", "Agent",
                        new Dictionary<string, object?> { ["description"] = "configure server", ["prompt"] = "set up the dev server" }),
                    (true, _) when asked < asks => new FunctionCallContent(asks == 1 ? "ask" : $"ask-{asked + 1}", "RequestInput",
                        new Dictionary<string, object?> { ["question"] = Question }),
                    (true, _) => "child final",
                    _ => "root final"
                };
            yield return step is FunctionCallContent call
                ? new ChatResponseUpdate(ChatRole.Assistant, [call]) { MessageId = "m-" + call.CallId }
                : new ChatResponseUpdate(ChatRole.Assistant, (string)step) { MessageId = "m-" + Guid.NewGuid().ToString("N") };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>The root calls <c>ChatRead</c> once, then answers; the read's result is kept.</summary>
    private sealed class ReadingClient : IChatClient
    {
        public string? ReadResult { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            await Task.Yield();
            if (list.SelectMany(m => m.Contents).OfType<FunctionResultContent>().FirstOrDefault(r => r.CallId == "read-1") is { } result)
            {
                ReadResult = result.Result?.ToString();
                yield return new ChatResponseUpdate(ChatRole.Assistant, "read done") { MessageId = "m-done" };
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("read-1", "ChatRead", new Dictionary<string, object?>())])
                {
                    MessageId = "m-read"
                };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
