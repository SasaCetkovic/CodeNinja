using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Jev;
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

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });

    private static string Spawn(string? model = null) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[]
        {
            new { index = 0, id = "spawn", type = "function", function = new { name = "Agent",
                arguments = model is null
                    ? JsonSerializer.Serialize(new { description = "fix typo", prompt = "fix the typo in README" })
                    : JsonSerializer.Serialize(new { description = "fix typo", prompt = "fix the typo in README", model }) } }
        } } } } });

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

    private async Task<Repl> CreateAsync(Settings settings, Handler parent, Handler child, IChildRouter? router = null,
        IJevClient? jevClient = null)
    {
        Directory.CreateDirectory(Project);
        var handlers = new Queue<Handler>([parent, child]);
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["parent"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) =>
            {
                lock (handlers)
                    return new ChatCompletionsClient(new HttpClient(handlers.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
            },
            SessionFolder = Sessions, ProfileName = "parent", UserHomeOverride = Home, ChildRouter = router, JevClient = jevClient });
    }

    private static List<JsonElement> Events(string path, string kind) => File.ReadLines(path)
        .Select(line => JsonDocument.Parse(line).RootElement.Clone())
        .Where(e => e.GetProperty("kind").GetString() == kind)
        .ToList();

    [Fact]
    public async Task DefaultRouter_WithUnsetJevKey_LogsOneNoKeyRouteDecision_AndChildUsesParentProfile()
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var parent = new Handler(Spawn(), Text("parent done"));
        var child = new Handler(Text("child done"));
        await using var repl = await CreateAsync(Settings(new JevSettings(ApiKey: "${" + unset + "}", Enabled: true)), parent, child);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        var request = Assert.Single(child.Requests);
        Assert.Equal("parent-model", request.GetProperty("model").GetString());
        Assert.Equal("high", request.GetProperty("reasoning_effort").GetString());

        var jev = Assert.Single(Events(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl"), "jev"));
        Assert.Equal("subagent.route", jev.GetProperty("point").GetString());
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("no-key", jev.GetProperty("fallbackReason").GetString());
        Assert.Equal(JsonValueKind.Null, jev.GetProperty("confidence").ValueKind);

        var resolution = Assert.Single(Events(Path.Combine(Sessions, repl.Session.SessionId + ".1.log.jsonl"), "agent-resolution"));
        Assert.Equal("parent", resolution.GetProperty("profile").GetString());
        Assert.Equal("parent", resolution.GetProperty("profileSource").GetString());
        Assert.Equal("profile", resolution.GetProperty("effortSource").GetString());
    }

    [Fact]
    public async Task DefaultRouter_NotOptedIn_SendsNothing_LogsOneDisabledRouteDecision_AndChildUsesParentProfile()
    {
        // A working client stands in for an exported key; without the user's jev.enabled opt-in nothing is sent.
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal)
        {
            ["profile"] = new("choice", Choice: "cheap", Confidence: 0.9),
            ["effort"] = new("score", Score: 0.14, Confidence: 0.8)
        };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers));
        var client = RecordingJevClient.Answering(new JevResult("jev-1.13.0", answers, raw.RootElement.Clone()));
        var parent = new Handler(Spawn(), Text("parent done"));
        var child = new Handler(Text("child done"));
        await using var repl = await CreateAsync(Settings(new JevSettings()), parent, child, jevClient: client);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        Assert.Empty(client.Requests);
        var request = Assert.Single(child.Requests);
        Assert.Equal("parent-model", request.GetProperty("model").GetString());

        var jev = Assert.Single(Events(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl"), "jev"));
        Assert.Equal("subagent.route", jev.GetProperty("point").GetString());
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("disabled", jev.GetProperty("fallbackReason").GetString());

        var resolution = Assert.Single(Events(Path.Combine(Sessions, repl.Session.SessionId + ".1.log.jsonl"), "agent-resolution"));
        Assert.Equal("parent", resolution.GetProperty("profileSource").GetString());
    }

    [Fact]
    public async Task JevRouter_ConfidentAnswer_RoutesChildProfileAndEffort()
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal)
        {
            ["profile"] = new("choice", Choice: "cheap", Confidence: 0.9),
            ["effort"] = new("score", Score: 0.14, Confidence: 0.8)
        };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers));
        var client = RecordingJevClient.Answering(new JevResult("jev-1.13.0", answers, raw.RootElement.Clone()));
        var diagnostics = new CapturingJevDiagnostics();
        var settings = Settings(new JevSettings(ApiKey: "", Enabled: true));
        var router = new JevChildRouter(new JevDecisions(client, settings.Jev, diagnostics), settings);
        var parent = new Handler(Spawn(), Text("parent done"));
        var child = new Handler(Text("child done"));
        await using var repl = await CreateAsync(settings, parent, child, router);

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

        var resolution = Assert.Single(Events(Path.Combine(Sessions, repl.Session.SessionId + ".1.log.jsonl"), "agent-resolution"));
        Assert.Equal("cheap", resolution.GetProperty("profile").GetString());
        Assert.Equal("route", resolution.GetProperty("profileSource").GetString());
        Assert.Equal("route", resolution.GetProperty("effortSource").GetString());

        var log = diagnostics.Single();
        Assert.Equal("subagent.route", log.Point);
        Assert.False(log.FallbackUsed);
        Assert.Equal(0.8, log.Confidence);
        Assert.Equal(new ChildRouteOpinion("cheap", "low"), log.Chosen);
    }

    [Fact]
    public async Task JevRouter_CallFixedModel_DoesNotConsultJev()
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal)
        {
            ["profile"] = new("choice", Choice: "reasoner", Confidence: 0.9),
            ["effort"] = new("score", Score: 2.0, Confidence: 0.9)
        };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers));
        var client = RecordingJevClient.Answering(new JevResult("jev-1.13.0", answers, raw.RootElement.Clone()));
        var diagnostics = new CapturingJevDiagnostics();
        var provider = new ProviderSettings("https://example.com/v1", "key");
        var settings = new Settings(
            DefaultProfile: "parent",
            Profiles: new(StringComparer.OrdinalIgnoreCase)
            {
                ["parent"] = new(ModelId: "parent-model", Provider: provider, PromptVariant: "glm", ReasoningEffort: "high"),
                ["plain"] = new(ModelId: "plain-model", Provider: provider, PromptVariant: "glm"),
                ["reasoner"] = new(ModelId: "reasoner-model", Provider: provider, PromptVariant: "glm", ReasoningEffort: "medium")
            },
            Jev: new JevSettings(ApiKey: "", Enabled: true));
        var router = new JevChildRouter(new JevDecisions(client, settings.Jev, diagnostics), settings);
        var parent = new Handler(Spawn(model: "plain"), Text("parent done"));
        var child = new Handler(Text("child done"));
        await using var repl = await CreateAsync(settings, parent, child, router);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        // The call fixes the model, so both route fields would be ignored: no Jev round-trip happens.
        Assert.Empty(client.Requests);
        Assert.Empty(diagnostics.Events);

        var request = Assert.Single(child.Requests);
        Assert.Equal("plain-model", request.GetProperty("model").GetString());
        Assert.False(request.TryGetProperty("reasoning_effort", out _));

        var resolution = Assert.Single(Events(Path.Combine(Sessions, repl.Session.SessionId + ".1.log.jsonl"), "agent-resolution"));
        Assert.Equal("plain", resolution.GetProperty("profile").GetString());
        Assert.Equal("call", resolution.GetProperty("profileSource").GetString());
        Assert.Equal("profile", resolution.GetProperty("effortSource").GetString());
    }
}
