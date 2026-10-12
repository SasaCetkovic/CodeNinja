using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Providers;
using CodeNinja.Tests.Search;
using CodeNinja.Tools;

namespace CodeNinja.Tests.Cli;

/// <summary>Proves the Repl's PreToolUse ask brake (FR7, NFR8): a confident "risky" blocks an asked-then-allowed call.</summary>
public sealed class ReplAskBrakeTests : IDisposable
{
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

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });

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
                        new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
                    }
                },
                finish_reason = "tool_calls"
            }
        }
    });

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

    private string WriteCreds(string id = "write") => ToolCall(id, "Write", new { file_path = Creds, content = "TOKEN=abc" });

    /// <summary>The recorded brake state's input holds the placeholder, never the content (Story 9.2).</summary>
    private void AssertWithheldInput(RecordingJevClient client)
    {
        var (state, _) = Assert.Single(BrakeRequests(client));
        Assert.DoesNotContain("TOKEN", state);
        using var doc = JsonDocument.Parse(state);
        Assert.Equal("Write", doc.RootElement.GetProperty("tool").GetString());
        Assert.Equal("{\"file_path\":" + JsonSerializer.Serialize(Creds) + ",\"content\":\"[withheld: sensitive file]\"}",
            doc.RootElement.GetProperty("input").GetRawText());
    }

    private async Task<Repl> CreateAsync(Settings settings, IJevClient? jev, params Handler[] handlers)
    {
        Directory.CreateDirectory(Project);
        var queue = new Queue<Handler>(handlers);
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) =>
            {
                lock (queue)
                    return new ChatCompletionsClient(new HttpClient(queue.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
            },
            SessionFolder = Sessions, ProfileName = "p", InitialMode = AgentMode.Edit, HookExecutor = new HookExecutor(),
            UserHomeOverride = Home, XdgConfigHomeOverride = Xdg, JevClient = jev });
    }

    /// <summary>Answers <c>risky</c> for the brake; any other point gets no answers (and falls back).</summary>
    private static RecordingJevClient Jev(double risky) => new((_, questions, _) =>
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal);
        if (questions.Any(q => q.Id == AskBrakePoint.RiskyQuestionId)) answers["risky"] = new JevAnswer("noul", Noul: risky);
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers));
        return Task.FromResult(new JevResult("jev-1.13.0", answers, raw.RootElement.Clone()));
    });

    private static List<(string State, IReadOnlyList<JevQuestion> Questions)> BrakeRequests(RecordingJevClient client) =>
        client.Requests.Where(r => r.Questions.Any(q => q.Id == AskBrakePoint.RiskyQuestionId)).ToList();

    private static List<JsonElement> BrakeEvents(Repl repl, string sessions) => BrakeEvents(repl.Session.SessionId, sessions);

    private static List<JsonElement> BrakeEvents(string sessionId, string sessions) =>
        JevEvents(sessionId, sessions).Where(e => e.GetProperty("point").GetString() == "hook.askBrake").ToList();

    private static List<JsonElement> JevEvents(string sessionId, string sessions)
    {
        string path = Path.Combine(sessions, sessionId + ".log.jsonl");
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

    [Fact]
    public async Task ConfidentRisky_BlocksTheCall_WithJevsReason_AndLogsOneDecision()
    {
        var client = Jev(0.95);
        var handler = new Handler(Deploy(), Text("ok"));
        await using var repl = await CreateAsync(Settings(), client, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("deploy it"));

        Assert.False(File.Exists(Marker));
        Assert.Equal("tool call blocked: " + AskBrakePoint.DenyReason("Confirm deploy"), ToolResult(handler.Requests[^1], "deploy"));
        var (state, questions) = Assert.Single(BrakeRequests(client));
        Assert.Single(questions);
        using (var doc = JsonDocument.Parse(state))
        {
            Assert.Equal("Bash", doc.RootElement.GetProperty("tool").GetString());
            Assert.Equal("Confirm deploy", doc.RootElement.GetProperty("hookReason").GetString());
            Assert.Equal("touch '" + Marker + "'", doc.RootElement.GetProperty("input").GetProperty("command").GetString());
        }

        var jev = Assert.Single(BrakeEvents(repl, Sessions));
        Assert.True(jev.GetProperty("chosen").GetBoolean());
        Assert.False(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal(0.95, jev.GetProperty("confidence").GetDouble());
    }

    [Fact]
    public async Task NotConfident_LetsTheCallRun_WithOneLowConfidenceDecision()
    {
        var client = Jev(0.6);
        var handler = new Handler(Deploy(), Text("ok"));
        await using var repl = await CreateAsync(Settings(), client, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("deploy it"));

        Assert.True(File.Exists(Marker));
        Assert.Single(BrakeRequests(client));
        var jev = Assert.Single(BrakeEvents(repl, Sessions));
        Assert.Equal("low-confidence", jev.GetProperty("fallbackReason").GetString());
        Assert.False(jev.GetProperty("chosen").GetBoolean());
    }

    [Fact]
    public async Task AskDefaultDeny_NeverConsultsJev_AndDeniesWithTheHookReason()
    {
        var client = Jev(0.01);
        var handler = new Handler(Deploy(), Text("ok"));
        await using var repl = await CreateAsync(Settings(askDefault: "deny"), client, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("deploy it"));

        Assert.False(File.Exists(Marker));
        Assert.Equal("tool call blocked: Confirm deploy", ToolResult(handler.Requests[^1], "deploy"));
        Assert.Empty(BrakeRequests(client));
        Assert.Empty(BrakeEvents(repl, Sessions));
    }

    [Fact]
    public async Task UnsetKey_RunsTheTool_WithOneNoKeyDecision()
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var handler = new Handler(Deploy(), Text("ok"));
        await using var repl = await CreateAsync(Settings(new JevSettings(ApiKey: "${" + unset + "}", Enabled: true)), null, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("deploy it"));

        Assert.True(File.Exists(Marker));
        var jev = Assert.Single(BrakeEvents(repl, Sessions));
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("no-key", jev.GetProperty("fallbackReason").GetString());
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
        var jev = Assert.Single(JevEvents(repl.Session.SessionId, Sessions));
        Assert.Equal("hook.askBrake", jev.GetProperty("point").GetString());
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("disabled", jev.GetProperty("fallbackReason").GetString());
        Assert.False(jev.GetProperty("chosen").GetBoolean());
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
    public async Task AskedWrite_ToAnOrdinaryFile_SendsTheInputUnchanged()
    {
        var client = Jev(0.1);
        string path = Path.Combine(Project, "a.txt");
        var handler = new Handler(ToolCall("write", "Write", new { file_path = path, content = "TOKEN=abc" }), Text("ok"));
        await using var repl = await CreateAsync(Settings(matcher: "Write", search: new SearchSettings(SensitiveFiles: ["*.secret"])), client, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("write the file"));

        var (state, _) = Assert.Single(BrakeRequests(client));
        using var doc = JsonDocument.Parse(state);
        Assert.Equal("{\"file_path\":" + JsonSerializer.Serialize(path) + ",\"content\":\"TOKEN=abc\"}",
            doc.RootElement.GetProperty("input").GetRawText());
    }

    [Fact]
    public async Task ChildSession_AskedWrite_ToAFileMatchingAnAddedPattern_SendsThePlaceholder()
    {
        var client = Jev(0.1);
        var parent = new Handler(ToolCall("spawn", "Agent", new { description = "write", prompt = "write the creds" }), Text("parent done"));
        var child = new Handler(WriteCreds("child-write"), Text("child done"));
        await using var repl = await CreateAsync(Settings(matcher: "Write", search: new SearchSettings(SensitiveFiles: ["*.secret"])), client, parent, child);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate the write"));

        Assert.Equal(2, child.Requests.Count);
        AssertWithheldInput(client);
        Assert.Single(BrakeEvents(repl.Session.SessionId + ".1", Sessions));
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
        Assert.Equal("tool call blocked: " + AskBrakePoint.DenyReason("Confirm deploy"), ToolResult(child.Requests[^1], "child-deploy"));
        Assert.Single(BrakeRequests(client));

        // DW-81: the child's decision lands in the child session log, not the parent's.
        string childId = repl.Session.SessionId + ".1";
        var jev = Assert.Single(BrakeEvents(childId, Sessions));
        Assert.Equal(childId, jev.GetProperty("session").GetString());
        Assert.True(jev.GetProperty("chosen").GetBoolean());
        Assert.False(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal(0.95, jev.GetProperty("confidence").GetDouble());
        Assert.Empty(BrakeEvents(repl, Sessions));
    }
}
