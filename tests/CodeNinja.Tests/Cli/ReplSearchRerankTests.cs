using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Providers;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Proves the Repl wires <c>search.rerank</c> into the session's and a child's <c>Search</c> tool (FR10): nothing is sent
/// without the opt-in, and withheld sensitive hits never reach Jev.
/// </summary>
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

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }, TestJson.Options);

    private static string Call(string name, object arguments, string id = "call") =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[]
        {
            new { index = 0, id, type = "function", function = new { name, arguments = JsonSerializer.Serialize(arguments, TestJson.Options) } }
        } } } } }, TestJson.Options);

    /// <summary>Two profiles, so a parent's <c>Agent</c> call makes its <c>subagent.route</c> decision before the child exists.</summary>
    private static Settings CreateSettings(JevSettings jev, SearchSettings? search = null) => new(
        DefaultProfile: "p",
        Profiles: new(StringComparer.OrdinalIgnoreCase)
        {
            ["p"] = new(ModelId: "m", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm"),
            ["q"] = new(ModelId: "m2", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm")
        },
        Search: search,
        Jev: jev);

    /// <summary>
    /// A Repl whose clients answer from <paramref name="handlers"/> in order: the root session first, then each child.
    /// </summary>
    private async Task<Repl> CreateAsync(Settings settings, IDecisionEngine? jev, params Handler[] handlers)
    {
        var queue = new Queue<Handler>(handlers);
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (profile, ids) =>
            {
                lock (queue)
                    return new ChatCompletionsClient(new HttpClient(queue.Dequeue()), profile, sessionCallIds: ids, disposeHttpClient: true);
            },
            SessionFolder = Sessions, ProfileName = "p", UserHomeOverride = Home, DecisionEngine = jev });
    }

    /// <summary>The content of the tool message answering <paramref name="callId"/> in the handler's last request.</summary>
    private static string ToolResult(Handler handler, string callId) =>
        handler.Requests[^1].GetProperty("messages").EnumerateArray()
            .Single(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == callId)
            .GetProperty("content").GetString()!;

    /// <summary>Every <c>jev</c> event of every diagnostics log in the session folder.</summary>
    private List<JsonElement> JevEvents() =>
        Directory.GetFiles(Sessions, "*.log.jsonl")
            .SelectMany(File.ReadLines)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(e => e.GetProperty("kind").GetString() == "jev")
            .ToList();

    [Fact]
    public async Task SearchCall_NotOptedIn_SendsNothing_LogsOneDisabledRerankDecision_AndKeepsGrepOrder()
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "b.txt"), "rerankTarget b\n");
        File.WriteAllText(Path.Combine(Project, "a.txt"), "rerankTarget a\n");
        // A working client stands in for an exported key; without the user's jev.enabled opt-in nothing is sent.
        var client = RecordingDecisionEngine.Answering(RecordingDecisionEngine.Result(relevant: 0.9, choice: "h2", confidence: 0.9,
            new Dictionary<string, double> { ["h1"] = 0.1, ["h2"] = 0.9 }));
        var handler = new Handler(Call("Search", new { query = "rerankTarget" }), Text("found it"));
        await using var repl = await CreateAsync(CreateSettings(new JevSettings()), client, handler);

        Assert.Equal(0, await repl.RunOneShotAsync("find the target"));

        Assert.Empty(client.Requests);
        Assert.Equal(string.Join('\n',
            Path.Combine(Project, "a.txt") + ":1:rerankTarget a",
            Path.Combine(Project, "b.txt") + ":1:rerankTarget b"), ToolResult(handler, "call"));
        var jev = Assert.Single(JevEvents());
        Assert.Equal(SessionFiles.IdOf(SessionFiles.Single(Sessions)), jev.GetProperty("session").GetString());
        Assert.Equal("search.rerank", jev.GetProperty("point").GetString());
        Assert.True(jev.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal("disabled", jev.GetProperty("fallbackReason").GetString());
        // The fallback logs Grep order (docs/jev.md).
        Assert.Equal("""{"order":["h1","h2"],"noRelevantHits":false}""", jev.GetProperty("chosen").GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptedInRerank_NeverSendsAWithheldHitToJev_AndTheResultStartsWithTheWithheldNotice(bool child)
    {
        // A gitignored .env and a denylisted *.secret, each holding a secret, next to two ordinary hits (Story 9.2).
        Directory.CreateDirectory(Project);
        using (var git = Process.Start(new ProcessStartInfo("git", ["init", "-q"])
               { WorkingDirectory = Project, RedirectStandardOutput = true, RedirectStandardError = true })!)
            git.WaitForExit();
        File.WriteAllText(Path.Combine(Project, ".gitignore"), ".env\n");
        File.WriteAllText(Path.Combine(Project, ".env"), "rerankTarget=postgres://u:pw@h/db\n");
        File.WriteAllText(Path.Combine(Project, "creds.secret"), "rerankTarget=hunter2\n");
        File.WriteAllText(Path.Combine(Project, "b.txt"), "rerankTarget b\n");
        File.WriteAllText(Path.Combine(Project, "a.txt"), "rerankTarget a\n");
        // A confident rerank answer over two hits; the other points get it too and fall back.
        var client = RecordingDecisionEngine.Answering(RecordingDecisionEngine.Result(relevant: 0.9, choice: "h2", confidence: 0.9,
            new Dictionary<string, double> { ["h1"] = 0.1, ["h2"] = 0.9 }));
        var settings = CreateSettings(new JevSettings(ApiKey: "", Enabled: true), new SearchSettings(SensitiveFiles: ["*.secret"]));
        var search = new Handler(Call("Search", new { query = "rerankTarget" }, "search"), Text("found it"));
        await using var repl = child
            ? await CreateAsync(settings, client,
                new Handler(Call("Agent", new { description = "find", prompt = "find the target" }, "spawn"), Text("parent done")), search)
            : await CreateAsync(settings, client, search);

        Assert.Equal(0, await repl.RunOneShotAsync("find the target"));

        // Jev saw the two kept hits only.
        string state = Assert.Single(client.Requests, r => r.Questions.Any(q => q.Id == "rank")).State;
        Assert.DoesNotContain(".env", state);
        Assert.DoesNotContain("postgres", state);
        Assert.DoesNotContain("creds", state);
        using (var doc = JsonDocument.Parse(state))
        {
            Assert.Equal(["a.txt:1", "b.txt:1"],
                doc.RootElement.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("at").GetString()));
        }

        // The result leads with the notice, then the kept hits in Jev's order.
        Assert.Equal(2, search.Requests.Count);
        string[] result = ToolResult(search, "search").Split('\n');
        Assert.StartsWith("[", result[0]);
        Assert.Contains("withheld", result[0]);
        Assert.Equal([Path.Combine(Project, "b.txt") + ":1:rerankTarget b", Path.Combine(Project, "a.txt") + ":1:rerankTarget a"],
            result[1..]);
        var rerank = Assert.Single(JevEvents(), e => e.GetProperty("point").GetString() == "search.rerank");
        Assert.False(rerank.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal(["h2", "h1"], rerank.GetProperty("chosen").GetProperty("order").EnumerateArray().Select(id => id.GetString()));
        Assert.False(rerank.GetProperty("chosen").GetProperty("noRelevantHits").GetBoolean());

        // No secret reached a request, the session files or the logs.
        foreach (string text in search.Requests.Select(r => r.GetRawText())
                     .Concat(Directory.GetFiles(Sessions, "*", SearchOption.AllDirectories).Select(LockedFile.Read)))
        {
            Assert.DoesNotContain("postgres", text);
            Assert.DoesNotContain("hunter2", text);
        }
    }
}
