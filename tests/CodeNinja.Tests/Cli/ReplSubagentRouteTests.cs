using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Providers;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

/// <summary>Proves the Repl routes open-ended children through <c>subagent.route</c> (FR11).</summary>
public sealed class ReplSubagentRouteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-subagent-route-").FullName;
    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");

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

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }, TestJson.Options);

    private static string Spawn() =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[]
        {
            new { index = 0, id = "spawn", type = "function", function = new { name = "Agent",
                arguments = JsonSerializer.Serialize(new { description = "fix typo", prompt = "fix the typo in README" }, TestJson.Options) } }
        } } } } }, TestJson.Options);

    private static Settings Settings(JevSettings jev) => new(
        DefaultProfile: "parent",
        Profiles: new(StringComparer.OrdinalIgnoreCase)
        {
            ["parent"] = new(ModelId: "parent-model", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm",
                ReasoningEffort: "high"),
            ["cheap"] = new(ModelId: "cheap-model", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm",
                ReasoningEffort: "medium")
        },
        Jev: jev);

    private async Task<Repl> CreateAsync(Settings settings, Handler parent, Handler child, IDecisionEngine jevClient, IChildRouter? router = null)
    {
        Directory.CreateDirectory(Project);
        var handlers = new Queue<Handler>([parent, child]);
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["parent"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) =>
            {
                lock (handlers)
                    return new ChatCompletionsClient(new HttpClient(handlers.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
            },
            SessionFolder = Sessions, ProfileName = "parent", UserHomeOverride = Home, DecisionEngine = jevClient, ChildRouter = router });
    }

    /// <summary>The <paramref name="kind"/> events of a session's diagnostics log; <paramref name="child"/> 1 is its first child's.</summary>
    private List<JsonElement> Events(string kind, int? child = null)
    {
        string id = SessionFiles.IdOf(SessionFiles.Single(Sessions)) + (child is null ? "" : "." + child);
        return File.ReadLines(Path.Combine(Sessions, id + ".log.jsonl"))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(e => e.GetProperty("kind").GetString() == kind)
            .ToList();
    }

    /// <summary>A Jev client answering the route questions confidently: the <c>cheap</c> profile at a low effort.</summary>
    private static RecordingDecisionEngine CheapRoute()
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal)
        {
            ["profile"] = new("choice", Choice: "cheap", Confidence: 0.9),
            ["effort"] = new("score", Score: 0.14, Confidence: 0.8)
        };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
        return RecordingDecisionEngine.Answering(new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone()));
    }

    [Fact]
    public async Task DefaultRouter_NotOptedIn_SendsNothing_LogsOneDisabledRouteDecision_AndChildUsesParentProfile()
    {
        // A working client stands in for an exported key; without the user's jev.enabled opt-in nothing is sent.
        var client = CheapRoute();
        var parent = new Handler(Spawn(), Text("parent done"));
        var child = new Handler(Text("child done"));
        await using var repl = await CreateAsync(Settings(new JevSettings()), parent, child, client);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        Assert.Empty(client.Requests);
        var request = Assert.Single(child.Requests);
        Assert.Equal("parent-model", request.GetProperty("model").GetString());

        var jev = Assert.Single(Events("jev"));
        Assert.Equal("subagent.route", jev.GetProperty("point").GetString());
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("disabled", jev.GetProperty("fallbackReason").GetString());
        // The fallback is an empty opinion (docs/jev.md).
        Assert.Equal("""{"model":null,"effort":null}""", jev.GetProperty("chosen").GetRawText());

        var resolution = Assert.Single(Events("agent-resolution", child: 1));
        Assert.Equal("parent", resolution.GetProperty("profileSource").GetString());
    }

    [Fact]
    public async Task JevRouter_ConfidentAnswer_RoutesChildProfileAndEffort()
    {
        var client = CheapRoute();
        var parent = new Handler(Spawn(), Text("parent done"));
        var child = new Handler(Text("child done"));
        await using var repl = await CreateAsync(Settings(new JevSettings(ApiKey: "", Enabled: true)), parent, child, client);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        var (state, _) = Assert.Single(client.Requests);
        using (var doc = JsonDocument.Parse(state))
        {
            Assert.Equal("fix the typo in README", doc.RootElement.GetProperty("task").GetString());
            Assert.Equal("parent", doc.RootElement.GetProperty("parentProfile").GetString());
        }

        var request = Assert.Single(child.Requests);
        Assert.Equal("cheap-model", request.GetProperty("model").GetString());
        Assert.Equal("low", request.GetProperty("reasoning_effort").GetString());

        var resolution = Assert.Single(Events("agent-resolution", child: 1));
        Assert.Equal("cheap", resolution.GetProperty("profile").GetString());
        Assert.Equal("low", resolution.GetProperty("effort").GetString());
        Assert.Equal("route", resolution.GetProperty("profileSource").GetString());
        Assert.Equal("route", resolution.GetProperty("effortSource").GetString());

        var jev = Assert.Single(Events("jev"));
        Assert.Equal("subagent.route", jev.GetProperty("point").GetString());
        Assert.False(jev.GetProperty("fallbackUsed").GetBoolean());
        // The decision's confidence is the profile pick's; the effort came along because its own score was confident.
        Assert.Equal(0.9, jev.GetProperty("confidence").GetDouble());
        Assert.Equal("cheap", jev.GetProperty("chosen").GetProperty("model").GetString());
        Assert.Equal("low", jev.GetProperty("chosen").GetProperty("effort").GetString());
    }

    /// <summary>A router that throws <paramref name="fault"/>, or else answers <paramref name="opinion"/>.</summary>
    private sealed class FixedRouter(ChildRouteOpinion opinion, Exception? fault = null) : IChildRouter
    {
        public ValueTask<ChildRouteOpinion> RouteAsync(ChildRouteRequest request, CancellationToken cancellationToken) =>
            fault is null ? ValueTask.FromResult(opinion) : ValueTask.FromException<ChildRouteOpinion>(fault);
    }

    [Theory]
    [InlineData("router-fault")]
    [InlineData("unknown-model")]
    public async Task ARouterFaultOrAnUnknownModel_LogsOneAgentRouteLine_WithItsFieldsInOrder_AndTheChildUsesTheParentProfile(string outcome)
    {
        var router = outcome == "router-fault"
            ? new FixedRouter(new ChildRouteOpinion(), new InvalidOperationException("router broke"))
            : new FixedRouter(new ChildRouteOpinion(Model: "missing", Effort: "low"));
        var parent = new Handler(Spawn(), Text("parent done"));
        var child = new Handler(Text("child done"));
        await using var repl = await CreateAsync(Settings(new JevSettings()), parent, child, CheapRoute(), router);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        Assert.Equal("parent-model", Assert.Single(child.Requests).GetProperty("model").GetString());
        string session = SessionFiles.IdOf(SessionFiles.Single(Sessions));
        string line = Assert.Single(File.ReadLines(Path.Combine(Sessions, session + ".log.jsonl")), l => l.Contains("\"kind\":\"agent-route\"", StringComparison.Ordinal));
        Assert.StartsWith("{\"ts\":\"", line);
        Assert.EndsWith(outcome == "router-fault"
                ? $$""","session":"{{session}}","kind":"agent-route","outcome":"router-fault","error":"InvalidOperationException: router broke"}"""
                : $$""","session":"{{session}}","kind":"agent-route","outcome":"unknown-model","model":"missing"}""",
            line);
    }
}
