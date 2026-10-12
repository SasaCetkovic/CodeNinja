using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Providers;
using CodeNinja.Search;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

/// <summary>Proves the Repl wires <c>search.rerank</c> into the session's <c>Search</c> tool (FR10).</summary>
public sealed class ReplSearchRerankTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-search-rerank-").FullName;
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

    private static string Call(string name, object arguments, string id = "call") =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[]
        {
            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments) } }
        } } } } });

    [Fact]
    public async Task SearchCall_WithUnsetJevKey_LogsOneNoKeyRerankDecision_AndKeepsGrepOrder()
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "b.txt"), "rerankTarget b\n");
        File.WriteAllText(Path.Combine(Project, "a.txt"), "rerankTarget a\n");
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: new(StringComparer.OrdinalIgnoreCase)
            {
                ["p"] = new(ModelId: "m", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
            },
            Jev: new JevSettings(ApiKey: "${" + unset + "}", Enabled: true));
        var handler = new Handler(Call("Search", new { query = "rerankTarget" }), Text("found it"));
        await using var repl = await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(handler), profile, sessionCallIds: ids,
                disposeHttpClient: true),
            SessionFolder = Sessions, ProfileName = "p", UserHomeOverride = Home });

        Assert.Equal(0, await repl.RunOneShotAsync("find the target"));

        string toolResult = handler.Requests[^1].GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;
        Assert.Equal(string.Join('\n',
            Path.Combine(Project, "a.txt") + ":1:rerankTarget a",
            Path.Combine(Project, "b.txt") + ":1:rerankTarget b"), toolResult);

        var events = File.ReadLines(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl"))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(e => e.GetProperty("kind").GetString() == "jev")
            .ToList();
        var jev = Assert.Single(events);
        Assert.Equal("search.rerank", jev.GetProperty("point").GetString());
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("no-key", jev.GetProperty("fallbackReason").GetString());
        Assert.Equal(["h1", "h2"], jev.GetProperty("chosen").GetProperty("order").EnumerateArray().Select(e => e.GetString()));
        Assert.False(jev.GetProperty("chosen").GetProperty("noRelevantHits").GetBoolean());
    }

    [Fact]
    public async Task SearchCall_NotOptedIn_SendsNothing_LogsOneDisabledRerankDecision_AndKeepsGrepOrder()
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "b.txt"), "rerankTarget b\n");
        File.WriteAllText(Path.Combine(Project, "a.txt"), "rerankTarget a\n");
        // A working client stands in for an exported key; without the user's jev.enabled opt-in nothing is sent.
        var client = RecordingJevClient.Answering(RecordingJevClient.Result(relevant: 0.9, choice: "h2", confidence: 0.9,
            new Dictionary<string, double> { ["h1"] = 0.1, ["h2"] = 0.9 }));
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: new(StringComparer.OrdinalIgnoreCase)
            {
                ["p"] = new(ModelId: "m", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
            },
            Jev: new JevSettings());
        var handler = new Handler(Call("Search", new { query = "rerankTarget" }), Text("found it"));
        await using var repl = await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(handler), profile, sessionCallIds: ids,
                disposeHttpClient: true),
            SessionFolder = Sessions, ProfileName = "p", UserHomeOverride = Home, JevClient = client });

        Assert.Equal(0, await repl.RunOneShotAsync("find the target"));

        Assert.Empty(client.Requests);
        string toolResult = handler.Requests[^1].GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;
        Assert.Equal(string.Join('\n',
            Path.Combine(Project, "a.txt") + ":1:rerankTarget a",
            Path.Combine(Project, "b.txt") + ":1:rerankTarget b"), toolResult);
        var jev = Assert.Single(JevEvents(repl.Session.SessionId));
        Assert.Equal("search.rerank", jev.GetProperty("point").GetString());
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("disabled", jev.GetProperty("fallbackReason").GetString());
    }

    [Fact]
    public async Task ChildSearchCall_LogsItsRerankDecision_InTheChildSessionLog()
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "b.txt"), "rerankTarget b\n");
        File.WriteAllText(Path.Combine(Project, "a.txt"), "rerankTarget a\n");
        var child = new Handler(Call("Search", new { query = "rerankTarget" }, "child-search"), Text("found it"));
        await using var repl = await CreateChildReplAsync(ChildSettings(), child);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate the search"));

        Assert.Equal(string.Join('\n',
            Path.Combine(Project, "a.txt") + ":1:rerankTarget a",
            Path.Combine(Project, "b.txt") + ":1:rerankTarget b"), ChildSearchResult(child));

        string childId = repl.Session.SessionId + ".1";
        var childEvents = JevEvents(childId);
        var jev = Assert.Single(childEvents, e => e.GetProperty("point").GetString() == "search.rerank");
        Assert.Equal(childId, jev.GetProperty("session").GetString());
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("no-key", jev.GetProperty("fallbackReason").GetString());
        Assert.DoesNotContain(childEvents, e => e.GetProperty("point").GetString() == "subagent.route");

        var parentEvents = JevEvents(repl.Session.SessionId);
        Assert.DoesNotContain(parentEvents, e => e.GetProperty("point").GetString() == "search.rerank");
        Assert.Contains(parentEvents, e => e.GetProperty("point").GetString() == "subagent.route");
    }

    [Fact]
    public async Task ChildSearchCall_HonorsTheRespectIgnoreSetting()
    {
        Directory.CreateDirectory(Project);
        using (var git = Process.Start(new ProcessStartInfo("git", ["init", "-q"])
               { WorkingDirectory = Project, RedirectStandardOutput = true, RedirectStandardError = true })!)
            git.WaitForExit();
        File.WriteAllText(Path.Combine(Project, ".gitignore"), "ignored.txt\n");
        File.WriteAllText(Path.Combine(Project, "ignored.txt"), "rerankTarget ignored\n");
        File.WriteAllText(Path.Combine(Project, "kept.txt"), "rerankTarget kept\n");
        var child = new Handler(Call("Search", new { query = "rerankTarget" }, "child-search"), Text("found it"));
        await using var repl = await CreateChildReplAsync(ChildSettings(new SearchSettings(RespectIgnore: true)), child);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate the search"));

        Assert.Equal(Path.Combine(Project, "kept.txt") + ":1:rerankTarget kept", ChildSearchResult(child));
    }

    /// <summary>A gitignored <c>.env</c> holding a secret next to two ordinary hits (Story 9.2).</summary>
    private void WriteSensitiveFixture()
    {
        Directory.CreateDirectory(Project);
        using (var git = Process.Start(new ProcessStartInfo("git", ["init", "-q"])
               { WorkingDirectory = Project, RedirectStandardOutput = true, RedirectStandardError = true })!)
            git.WaitForExit();
        File.WriteAllText(Path.Combine(Project, ".gitignore"), ".env\n");
        File.WriteAllText(Path.Combine(Project, ".env"), "rerankTarget=postgres://u:pw@h/db\n");
        File.WriteAllText(Path.Combine(Project, "b.txt"), "rerankTarget b\n");
        File.WriteAllText(Path.Combine(Project, "a.txt"), "rerankTarget a\n");
    }

    /// <summary>A confident rerank answer over two hits, recorded; other points get it too and fall back.</summary>
    private static RecordingJevClient RerankClient() => RecordingJevClient.Answering(RecordingJevClient.Result(relevant: 0.9,
        choice: "h2", confidence: 0.9, new Dictionary<string, double> { ["h1"] = 0.1, ["h2"] = 0.9 }));

    private static string RerankState(RecordingJevClient client) =>
        Assert.Single(client.Requests, r => r.Questions.Any(q => q.Id == SearchRerankPoint.RankQuestionId)).State;

    private void AssertOnlyKeptHits(string state)
    {
        Assert.DoesNotContain(".env", state);
        Assert.DoesNotContain("postgres", state);
        Assert.DoesNotContain("creds", state);
        using var doc = JsonDocument.Parse(state);
        Assert.Equal(["a.txt:1", "b.txt:1"],
            doc.RootElement.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("at").GetString()));
    }

    [Fact]
    public async Task SearchCall_OptedIn_RerankStateHasNoWithheldHit_AndResultStartsWithTheNotice()
    {
        WriteSensitiveFixture();
        var client = RerankClient();
        var settings = new Settings(
            DefaultProfile: "p",
            Profiles: new(StringComparer.OrdinalIgnoreCase)
            {
                ["p"] = new(ModelId: "m", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
            },
            Jev: new JevSettings(ApiKey: "", Enabled: true));
        var handler = new Handler(Call("Search", new { query = "rerankTarget" }), Text("found it"));
        await using var repl = await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) => new ChatCompletionsClient(new HttpClient(handler), profile, sessionCallIds: ids,
                disposeHttpClient: true),
            SessionFolder = Sessions, ProfileName = "p", UserHomeOverride = Home, JevClient = client });

        Assert.Equal(0, await repl.RunOneShotAsync("find the target"));

        AssertOnlyKeptHits(RerankState(client));
        string toolResult = handler.Requests[^1].GetProperty("messages").EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;
        Assert.Equal(string.Join('\n', "[1 match in sensitive files withheld]",
            Path.Combine(Project, "b.txt") + ":1:rerankTarget b",
            Path.Combine(Project, "a.txt") + ":1:rerankTarget a"), toolResult);
        var jev = Assert.Single(JevEvents(repl.Session.SessionId), e => e.GetProperty("point").GetString() == "search.rerank");
        Assert.False(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.DoesNotContain("postgres", File.ReadAllText(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl")));
    }

    [Fact]
    public async Task ChildSearchCall_OptedIn_UsesTheConfiguredDenylist_AndRerankSeesOnlyKeptHits()
    {
        WriteSensitiveFixture();
        File.WriteAllText(Path.Combine(Project, "creds.secret"), "rerankTarget=hunter2\n");
        var client = RerankClient();
        var child = new Handler(Call("Search", new { query = "rerankTarget" }, "child-search"), Text("found it"));
        var settings = ChildSettings(new SearchSettings(SensitiveFiles: ["*.secret"])) with { Jev = new JevSettings(ApiKey: "", Enabled: true) };
        await using var repl = await CreateChildReplAsync(settings, child, client);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate the search"));

        AssertOnlyKeptHits(RerankState(client));
        string result = ChildSearchResult(child);
        Assert.StartsWith("[2 matches in sensitive files withheld]\n", result);
        Assert.DoesNotContain("hunter2", result);
        Assert.DoesNotContain("postgres", result);
    }

    /// <summary>Two profiles, so the parent's subagent.route decision is made (and logged with no-key) before the child exists.</summary>
    private static Settings ChildSettings(SearchSettings? search = null) => new(
        DefaultProfile: "p",
        Profiles: new(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new(ModelId: "m", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm"),
            ["q"] = new(ModelId: "m2", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
        },
        Search: search,
        Jev: new JevSettings(ApiKey: "${CN_JEV_UNSET_" + Guid.NewGuid().ToString("N") + "}", Enabled: true));

    /// <summary>A Repl whose parent spawns one <c>Agent</c>; the child's rounds come from <paramref name="child"/>.</summary>
    private async Task<Repl> CreateChildReplAsync(Settings settings, Handler child, IJevClient? jev = null)
    {
        var parent = new Handler(Call("Agent", new { description = "find", prompt = "find the target" }, "spawn"), Text("parent done"));
        var queue = new Queue<Handler>([parent, child]);
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) =>
            {
                lock (queue)
                    return new ChatCompletionsClient(new HttpClient(queue.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
            },
            SessionFolder = Sessions, ProfileName = "p", UserHomeOverride = Home, JevClient = jev });
    }

    private static string ChildSearchResult(Handler child)
    {
        Assert.Equal(2, child.Requests.Count);
        return child.Requests[^1].GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == "child-search")
            .GetProperty("content").GetString()!;
    }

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
}
