using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Exceptions;
using CodeNinja.Hooks;
using CodeNinja.Providers;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The Repl's PreToolUse ask brake (FR7, NFR8): a confident hazard blocks an asked-then-allowed call, also a child's;
/// without the <c>jev.enabled</c> opt-in nothing is asked; a sensitive file's content never reaches Jev.
/// </summary>
public sealed class ReplAskBrakeTests : IDisposable
{
    /// <summary>The id of the brake's first hazard question, the one these tests answer.</summary>
    private const string DataLoss = "dataLoss";

    private const string AskOutput =
        "{\"hookSpecificOutput\":{\"permissionDecision\":\"ask\",\"permissionDecisionReason\":\"Confirm deploy\"}}";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-ask-brake-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "xdg");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Marker => Path.Combine(Project, "deployed.txt");

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Handler(params string[] rounds) : HttpMessageHandler
    {
        private readonly Queue<string> _rounds = new(rounds);
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone());
            string response = _rounds.Count > 0 ? _rounds.Dequeue() : Text("done");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class HookExecutor : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new HookProcessOutput(0, AskOutput, string.Empty, false, TimeSpan.FromMilliseconds(1)));
    }

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }, TestJson.Options);

    private static string ToolCall(string id, string name, object arguments) => JsonSerializer.Serialize(new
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

    private string Deploy(string id = "deploy") => ToolCall(id, "Bash", new { command = "touch '" + Marker + "'" });

    private static Settings Settings(JevSettings? jev = null, string? askDefault = null, string matcher = "Bash",
        SearchSettings? search = null) => new(
        DefaultProfile: "p",
        Profiles: new(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new(ModelId: "m", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
        },
        Hooks: new HookSettings(AskDefault: askDefault, PreToolUse: [new(Matcher: matcher, Hooks: [new(Command: "gate")])]),
        Jev: jev ?? new JevSettings(ApiKey: "", Enabled: true),
        Search: search);

    private string Creds => Path.Combine(Project, "creds.secret");

    private string WriteCreds() => ToolCall("write", "Write", new { file_path = Creds, content = "TOKEN=abc" });

    /// <summary>The recorded brake state's input holds the placeholder, never the content (Story 9.2).</summary>
    private void AssertWithheldInput(RecordingDecisionEngine client)
    {
        var (state, _) = Assert.Single(BrakeRequests(client));
        Assert.DoesNotContain("TOKEN", state);
        using var doc = JsonDocument.Parse(state);
        Assert.Equal("Write", doc.RootElement.GetProperty("tool").GetString());
        Assert.Equal("{\"file_path\":" + JsonSerializer.Serialize(Creds, TestJson.Options) + ",\"content\":\"[withheld: sensitive file]\"}",
            doc.RootElement.GetProperty("input").GetRawText());
    }

    private async Task<Repl> CreateAsync(Settings settings, IDecisionEngine? jev, params Handler[] handlers)
    {
        Directory.CreateDirectory(Project);
        var queue = new Queue<Handler>(handlers);
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) =>
            {
                lock (queue)
                    return new ChatCompletionsClient(new HttpClient(queue.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
            },
            SessionFolder = Sessions, ProfileName = "p", InitialMode = AgentMode.Edit, HookExecutor = new HookExecutor(),
            UserHomeOverride = Home, XdgConfigHomeOverride = Xdg, DecisionEngine = jev });
    }

    /// <summary>
    /// Answers the brake's hazards, <c>dataLoss</c> with <paramref name="risky"/> and the others with 0; any other point
    /// gets no answers (and falls back).
    /// </summary>
    private static RecordingDecisionEngine Jev(double risky) => new((_, questions, _) =>
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
        if (questions.Any(q => q.Id == DataLoss))
            foreach (var hazard in AskBrakePoint.Hazards)
                answers[hazard.Id] = new DecisionAnswer("noul", Noul: hazard.Id == DataLoss ? risky : 0);
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        return Task.FromResult(new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone()));
    });

    private static List<(string State, IReadOnlyList<DecisionQuestion> Questions)> BrakeRequests(RecordingDecisionEngine client) =>
        client.Requests.Where(r => r.Questions.Any(q => q.Id == DataLoss)).ToList();

    /// <summary>The id of the parent session, the one session file in the folder (child files are not listed).</summary>
    private string SessionId => SessionFiles.IdOf(SessionFiles.Single(Sessions));

    private List<JsonElement> BrakeEvents(string sessionId) =>
        JevEvents(sessionId).Where(e => e.GetProperty("point").GetString() == "hook.askBrake").ToList();

    private List<JsonElement> JevEvents(string sessionId)
    {
        string path = Path.Combine(Sessions, sessionId + ".log.jsonl");
        return File.Exists(path)
            ? File.ReadLines(path)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .Where(e => e.GetProperty("kind").GetString() == "jev")
                .ToList()
            : [];
    }

    private static string ToolResult(JsonElement request, string callId) => request.GetProperty("messages").EnumerateArray()
        .Single(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == callId)
        .GetProperty("content").GetString()!;

    [Theory]
    [InlineData(0.95, true)]
    [InlineData(0.6, false)]
    public async Task ConfidentRisky_BlocksTheCall_WithJevsReason_AndLogsOneDecision(double risky, bool blocked)
    {
        var client = Jev(risky);
        var handler = new Handler(Deploy(), Text("ok"));
        await using var repl = await CreateAsync(Settings(), client, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("deploy it"));

        // Only a confident "risky" blocks; a less confident one lets the asked call run.
        Assert.Equal(!blocked, File.Exists(Marker));
        var (state, questions) = Assert.Single(BrakeRequests(client));
        Assert.Equal(4, questions.Count);
        using (var doc = JsonDocument.Parse(state))
        {
            Assert.Equal("Bash", doc.RootElement.GetProperty("tool").GetString());
            Assert.Equal("Confirm deploy", doc.RootElement.GetProperty("hookReason").GetString());
            Assert.Equal("touch '" + Marker + "'", doc.RootElement.GetProperty("input").GetProperty("command").GetString());
        }

        var jev = Assert.Single(BrakeEvents(SessionId));
        if (blocked)
        {
            Assert.Equal(DataLoss, jev.GetProperty("chosen").GetString());
            string result = ToolResult(handler.Requests[^1], "deploy");
            Assert.StartsWith("tool call blocked:", result);
            Assert.Contains("Jev judged this action risky: The action could destroy or corrupt data. Hook reason: Confirm deploy", result);
            Assert.False(jev.GetProperty("fallbackUsed").GetBoolean());
            Assert.Equal(0.95, jev.GetProperty("confidence").GetDouble());
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, jev.GetProperty("chosen").ValueKind);
            Assert.Equal("low-confidence", jev.GetProperty("fallbackReason").GetString());
        }
    }

    /// <summary>
    /// The 401 row of the I/O matrix through the REPL: the session's first brake decision gets a 401 and logs
    /// <c>http-error</c>, and the next one logs <c>backoff</c> without asking the engine; both asked calls run (fail-open).
    /// </summary>
    [Fact]
    public async Task AfterA401_TheNextDecision_LogsBackoff_WithoutARequest()
    {
        var client = RecordingDecisionEngine.Throwing(new DecisionEngineException("Jev request failed with HTTP 401.", 401));
        string secondMarker = Path.Combine(Project, "deployed-again.txt");
        var handler = new Handler(Deploy("first"), ToolCall("second", "Bash", new { command = "touch '" + secondMarker + "'" }), Text("ok"));
        await using var repl = await CreateAsync(Settings(), client, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("deploy it twice"));

        Assert.True(File.Exists(Marker));
        Assert.True(File.Exists(secondMarker));
        Assert.Single(client.Requests);
        Assert.Equal(["http-error", "backoff"], BrakeEvents(SessionId).Select(e => e.GetProperty("fallbackReason").GetString()));
    }

    /// <summary>
    /// The backoff covers the REPL's sub-agents: after the root's brake decision gets a 401, a spawned child's asked call
    /// logs <c>backoff</c> in the child's own log without asking the engine.
    /// </summary>
    [Fact]
    public async Task AfterARoot401_AChildsDecision_LogsBackoff_WithoutARequest()
    {
        var client = RecordingDecisionEngine.Throwing(new DecisionEngineException("Jev request failed with HTTP 401.", 401));
        var parent = new Handler(Deploy(), ToolCall("spawn", "Agent", new { description = "deploy", prompt = "run the deploy" }),
            Text("parent done"));
        var child = new Handler(Deploy("child-deploy"), Text("child done"));
        await using var repl = await CreateAsync(Settings(), client, parent, child);

        Assert.Equal(0, await repl.RunOneShotAsync("deploy, then delegate the deploy"));

        Assert.Single(client.Requests);
        Assert.Equal(["http-error"], BrakeEvents(SessionId).Select(e => e.GetProperty("fallbackReason").GetString()));
        Assert.Equal(["backoff"], BrakeEvents(SessionId + ".1").Select(e => e.GetProperty("fallbackReason").GetString()));
    }

    [Fact]
    public async Task NotOptedIn_RunsTheTool_WithoutAskingJev_AndLogsOneDisabledDecision()
    {
        // A working client stands in for an exported key; without the user's jev.enabled opt-in nothing is sent.
        var client = Jev(0.95);
        var handler = new Handler(Deploy(), Text("ok"));
        await using var repl = await CreateAsync(Settings(new JevSettings(), askDefault: "allow"), client, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("deploy it"));

        Assert.True(File.Exists(Marker));
        Assert.Empty(client.Requests);
        var jev = Assert.Single(JevEvents(SessionId));
        Assert.Equal("hook.askBrake", jev.GetProperty("point").GetString());
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("disabled", jev.GetProperty("fallbackReason").GetString());
        Assert.Equal(JsonValueKind.Null, jev.GetProperty("chosen").ValueKind);
    }

    [Fact]
    public async Task AskedWrite_ToAFileMatchingAnAddedPattern_SendsThePlaceholder_NotTheContent()
    {
        var client = Jev(0.1);
        var handler = new Handler(WriteCreds(), Text("ok"));
        await using var repl = await CreateAsync(Settings(matcher: "Write", search: new SearchSettings(SensitiveFiles: ["*.secret"])), client, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("write the creds"));

        AssertWithheldInput(client);
        // The brake filters only what Jev sees; the call itself runs unchanged.
        Assert.Equal("TOKEN=abc", File.ReadAllText(Creds));
    }

    [Fact]
    public async Task ChildSession_ConfidentRisky_BlocksTheChildsCall()
    {
        var client = Jev(0.95);
        var parent = new Handler(ToolCall("spawn", "Agent", new { description = "deploy", prompt = "run the deploy" }), Text("parent done"));
        var child = new Handler(Deploy("child-deploy"), Text("child done"));
        await using var repl = await CreateAsync(Settings(), client, parent, child);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate the deploy"));

        Assert.False(File.Exists(Marker));
        Assert.Equal(2, child.Requests.Count);
        string result = ToolResult(child.Requests[^1], "child-deploy");
        Assert.StartsWith("tool call blocked:", result);
        Assert.Contains("Confirm deploy", result);
        Assert.Single(BrakeRequests(client));

        // DW-81: the child's decision lands in the child session log, not the parent's.
        string childId = SessionId + ".1";
        var jev = Assert.Single(BrakeEvents(childId));
        Assert.Equal(childId, jev.GetProperty("session").GetString());
        Assert.Equal(DataLoss, jev.GetProperty("chosen").GetString());
        Assert.False(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal(0.95, jev.GetProperty("confidence").GetDouble());
        Assert.Empty(BrakeEvents(SessionId));
    }
}
