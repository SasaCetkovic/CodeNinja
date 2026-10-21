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
        Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm",
                Effort: "high"),
            new("cheap", Type: "sub", Model: "cheap-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm",
                Effort: "low", Cost: "economy")
        ],
        Jev: jev);

    private async Task<Repl> CreateAsync(Settings settings, Handler parent, Handler child, IDecisionEngine jevClient, IChildRouter? router = null)
    {
        Directory.CreateDirectory(Project);
        var handlers = new Queue<Handler>([parent, child]);
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("parent"), new OneShotTerminal(new StringWriter(), new StringWriter()),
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

    /// <summary>A Jev client answering the route question confidently with <paramref name="profile" />.</summary>
    private static RecordingDecisionEngine CheapRoute(string profile = "cheap")
    {
        var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal)
        {
            ["profile"] = new("choice", Choice: profile, Confidence: 0.9)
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
        Assert.Equal("""{"model":null}""", jev.GetProperty("chosen").GetRawText());

        var resolution = Assert.Single(Events("agent-resolution", child: 1));
        Assert.Equal("parent", resolution.GetProperty("profileSource").GetString());
    }

    [Fact]
    public async Task JevRouter_ConfidentAnswer_RoutesTheChildToTheProfile_WithTheProfilesEffort()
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
            Assert.Equal("balanced", doc.RootElement.GetProperty("policy").GetString());
        }

        var request = Assert.Single(child.Requests);
        Assert.Equal("cheap-model", request.GetProperty("model").GetString());
        Assert.Equal("low", request.GetProperty("reasoning_effort").GetString());

        var resolution = Assert.Single(Events("agent-resolution", child: 1));
        Assert.Equal("cheap", resolution.GetProperty("profile").GetString());
        Assert.Equal("low", resolution.GetProperty("effort").GetString());
        Assert.Equal("route", resolution.GetProperty("profileSource").GetString());
        Assert.Equal("profile", resolution.GetProperty("effortSource").GetString());

        var jev = Assert.Single(Events("jev"));
        Assert.Equal("subagent.route", jev.GetProperty("point").GetString());
        Assert.False(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal(0.9, jev.GetProperty("confidence").GetDouble());
        Assert.Equal("""{"model":"cheap"}""", jev.GetProperty("chosen").GetRawText());
    }

    /// <summary>
    /// The acceptance scenario: <c>fast</c> (sub, economy) and <c>smart</c> (main, premium, a description) with Jev on and a
    /// fake engine that picks <c>fast</c>. The options name both with their decision data, the state holds the policy, no
    /// key or endpoint appears anywhere in the request, and the child runs on <c>fast</c> with <c>fast</c>'s effort.
    /// </summary>
    [Fact]
    public async Task AnOpenEndedChild_IsRoutedByPolicyOverTheProfilesDecisionData_AndRunsOnThePick()
    {
        var settings = new Settings(
            DefaultProfile: "smart",
            Profiles: [
                new("smart", Provider: "test", Model: "smart-model", Endpoint: "https://smart.example.com/v1", ApiKey: "smart-secret",
                    PromptVariant: "glm", Effort: "high", Cost: "premium", Description: "Careful reasoning for hard, open-ended work."),
                new("fast", Type: "sub", Provider: "test", Model: "fast-model", Endpoint: "https://fast.example.com/v1", ApiKey: "fast-secret",
                    PromptVariant: "glm", Effort: "low", Cost: "economy")
            ],
            Agents: new AgentsSettings(Routing: new RoutingSettings(RoutingSettings.Economy)),
            Jev: new JevSettings(ApiKey: "", Enabled: true));
        var engine = CheapRoute("fast");
        var parent = new Handler(Spawn(), Text("parent done"));
        var child = new Handler(Text("child done"));
        Directory.CreateDirectory(Project);
        var handlers = new Queue<Handler>([parent, child]);
        await using (var repl = await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("smart"),
                         new OneShotTerminal(new StringWriter(), new StringWriter()),
                         new ReplOptions { SessionClientFactory = (profile, ids) =>
                         {
                             lock (handlers)
                                 return new ChatCompletionsClient(new HttpClient(handlers.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
                         },
                         SessionFolder = Sessions, ProfileName = "smart", UserHomeOverride = Home, DecisionEngine = engine }))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));
        }

        var (state, questions) = Assert.Single(engine.Requests);
        var choice = Assert.IsType<ChoiceQuestion>(Assert.Single(questions));
        Assert.Equal("type main; provider test; model smart-model; effort high; cost premium. Careful reasoning for hard, open-ended work.",
            choice.Options["smart"]);
        Assert.Equal("type sub; provider test; model fast-model; effort low; cost economy.", choice.Options["fast"]);
        Assert.Contains("under the policy `economy`", choice.Instructions);
        using (var doc = JsonDocument.Parse(state))
        {
            Assert.Equal("economy", doc.RootElement.GetProperty("policy").GetString());
        }

        string wire = state + JsonSerializer.Serialize(questions.Select(q => new { q.Id, q.Instructions, Options = ((ChoiceQuestion)q).Options }), TestJson.Options);
        foreach (string secret in new[] { "smart-secret", "fast-secret", "example.com", "endpoint", "apiKey" })
        {
            Assert.DoesNotContain(secret, wire);
        }

        var request = Assert.Single(child.Requests);
        Assert.Equal("fast-model", request.GetProperty("model").GetString());
        Assert.Equal("low", request.GetProperty("reasoning_effort").GetString());
    }

    /// <summary>
    /// The acceptance scenario for denied providers: the user denies <c>fireworks</c> and the project's deny list omits it.
    /// A call naming a fireworks profile, and a route fallback to a fireworks parent, both end in their <c>error:</c> line,
    /// and no request reaches that provider.
    /// </summary>
    [Theory]
    [InlineData("call")]
    [InlineData("fallback")]
    public async Task AUserDeniedProvider_StaysDenied_ForExplicitAndFallbackChoices(string path)
    {
        var xdg = Path.Combine(_root, "xdg");
        Directory.CreateDirectory(Path.Combine(xdg, "codeninja"));
        Directory.CreateDirectory(Path.Combine(Project, ".codeninja"));
        File.WriteAllText(Path.Combine(xdg, "codeninja", "settings.json"), """
            {"agents":{"routing":{"deniedProviders":["fireworks"]}},
             "providers": {
                 "fireworks": {"endpoint": "https://api.fireworks.ai/inference/v1", "apiKey": "k"},
                 "zhipu": {"endpoint": "https://open.bigmodel.cn/api/paas/v4/", "apiKey": "k"}
             },
             "profiles":[
                 {"name": "fw", "type": "main", "provider": "fireworks", "model": "accounts/fireworks/models/glm-5p3", "promptVariant": "glm"},
                 {"name": "ok", "type": "main", "provider": "zhipu", "model": "glm-5.3", "promptVariant": "glm"}
             ]}
            """);
        File.WriteAllText(Path.Combine(Project, ".codeninja", "settings.json"), """
            {"agents":{"routing":{"deniedProviders":["anthropic"]}}}
            """);
        var settings = SinkLoggers.UnloggedSettings.Load(Project, null, xdg, Home, TextWriter.Null) with { Jev = new JevSettings(ApiKey: "") };
        Assert.Equal(["fireworks", "anthropic"], settings.Agents!.Routing!.DeniedProviders!);

        string arguments = path == "call"
            ? JsonSerializer.Serialize(new { description = "d", prompt = "p", model = "fw" }, TestJson.Options)
            : JsonSerializer.Serialize(new { description = "d", prompt = "p" }, TestJson.Options);
        string spawn = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[]
        {
            new { index = 0, id = "spawn", type = "function", function = new { name = "Agent", arguments } }
        } } } } }, TestJson.Options);
        var parent = new Handler(spawn, Text("parent done"));
        string parentName = path == "call" ? "ok" : "fw";
        var created = new List<string?>();
        await using (var repl = await TestRepl.CreateAsync(Project, settings, ProfileResolver.ResolveProfile(settings, parentName),
                         new OneShotTerminal(new StringWriter(), new StringWriter()),
                         new ReplOptions { SessionClientFactory = (profile, ids) =>
                         {
                             lock (created) created.Add(profile.Model);
                             return new ChatCompletionsClient(new HttpClient(parent), profile, sessionCallIds: ids, disposeHttpClient: true);
                         },
                         SessionFolder = Sessions, ProfileName = parentName, UserHomeOverride = Home }))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));
        }

        // The parent's two requests only; no child client was made.
        Assert.Equal(2, parent.Requests.Count);
        Assert.Single(created);
        var result = parent.Requests[1].GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString();
        Assert.Equal(path == "call"
            ? "error: profile 'fw' uses provider 'fireworks', which agents.routing.deniedProviders denies"
            : "error: no permitted profile for the sub-agent: the parent's profile 'fw' uses provider 'fireworks', which " +
              "agents.routing.deniedProviders denies; name a permitted profile with model: ok", result);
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
            : new FixedRouter(new ChildRouteOpinion(Model: "missing"));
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
