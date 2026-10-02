using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;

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
            Jev: new JevSettings(ApiKey: "${" + unset + "}"));
        var handler = new Handler(Call("Search", new { query = "rerankTarget" }), Text("found it"));
        using var repl = new Repl(Project, settings, settings.Profiles!["p"], new OneShotTerminal(new StringWriter(), new StringWriter()),
            sessionClientFactory: (profile, ids) => new ChatCompletionsClient(new HttpClient(handler), profile, sessionCallIds: ids,
                disposeHttpClient: true),
            sessionFolder: Sessions, profileName: "p", userHomeOverride: Home);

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
}
