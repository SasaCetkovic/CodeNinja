using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tests.Providers.ChatGpt;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The REPL's ChatGPT sign-in check where an unset <c>${VAR}</c> key is treated today (Story 14.3): child resolution
/// and resume, on the built-in <c>chatgpt/gpt-6.3-astra</c> profile. The REPL gets one sign-in over this test's own
/// folders, with a clock that never moves and an OAuth client without a network, so no developer folder is read and
/// nothing is refreshed. Providers are fake handlers.
/// </summary>
public sealed class ReplChatGptSignInCheckTests : IDisposable
{
    /// <summary>The built-in ChatGPT profile.</summary>
    private const string ChatGpt = "chatgpt/gpt-6.3-astra";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-chatgpt-check-").FullName;
    private readonly SeededSecrets _secrets = new();
    private readonly UnreachableHandler _oauthNetwork = new();

    private string Project => Path.Combine(_root, "project");
    private string Home => Path.Combine(_root, "home");
    private string Sessions => Path.Combine(_root, "sessions");
    private string AuthFile => Path.Combine(_root, "state", "codeninja", "auth.json");
    private string CodexHome => Path.Combine(_root, "codex");

    public ReplChatGptSignInCheckTests() => Directory.CreateDirectory(Project);

    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>Answers every request with the next scripted Chat Completions stream and records the request bodies.</summary>
    private sealed class Handler(params string[] rounds) : HttpMessageHandler
    {
        private readonly Queue<string> _rounds = new(rounds);
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            string response;
            lock (Requests)
            {
                Requests.Add(JsonDocument.Parse(body).RootElement.Clone());
                response = _rounds.Count > 0 ? _rounds.Dequeue() : Text("done");
            }

            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + response + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static string Text(string content) => FakeChatSse.Text(content);

    /// <summary>An Agent call that names the ChatGPT profile as the child's model.</summary>
    private static string Spawn() =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[]
        {
            new { index = 0, id = "spawn", type = "function", function = new { name = "Agent",
                arguments = JsonSerializer.Serialize(new { description = "fix typo", prompt = "fix the typo in README", model = ChatGpt }, TestJson.Options) } }
        } } } } }, TestJson.Options);

    /// <summary>A key-signed parent, plus the built-in ChatGPT profile under its own name.</summary>
    private static Settings Settings() => new(
        DefaultProfile: "parent",
        Profiles: [
            new("parent", Model: "parent-model", Endpoint: "https://example.com/v1", ApiKey: "key", PromptVariant: "glm",
                Effort: "high"),
            TestProfiles.Shipped(ChatGpt)
        ],
        Jev: new JevSettings(ApiKey: ""));

    public enum Seed { None, Own, OwnExpired, Codex, CodexExpired }

    private ChatGptSignIn SignIn(Seed seed)
    {
        switch (seed)
        {
            case Seed.Own: _secrets.WriteOwn(AuthFile, FakeClock.Start.AddHours(1)); break;
            case Seed.OwnExpired: _secrets.WriteOwn(AuthFile, FakeClock.Start.AddDays(-30)); break;
            case Seed.Codex: _secrets.WriteCodex(CodexHome, FakeClock.Start.AddHours(1)); break;
            case Seed.CodexExpired: _secrets.WriteCodex(CodexHome, FakeClock.Start.AddHours(-1)); break;
        }

        return new ChatGptSignIn(new ChatGptCredentialStore(AuthFile), CodexHome,
            new ChatGptOAuth(new HttpClient(_oauthNetwork)), new FakeClock());
    }

    /// <summary>
    /// A REPL whose every provider client is a Chat Completions client over <paramref name="handler"/>, whatever the
    /// profile: the handler sees the model each request names.
    /// </summary>
    private async Task<Repl> CreateAsync(Handler handler, ChatGptSignIn signIn, ITerminal? terminal = null, string profile = "parent")
    {
        var settings = Settings();
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed(profile),
            terminal ?? new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (p, ids) => new ChatCompletionsClient(new HttpClient(handler, disposeHandler: false), p,
                sessionCallIds: ids, disposeHttpClient: true),
            SessionFolder = Sessions, ProfileName = profile, UserHomeOverride = Home, ChatGptSignIn = signIn });
    }

    private static string ToolResult(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Single(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;

    private string[] ChildFiles(string sessionId) => Directory.GetFiles(Sessions, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(Sessions, f))
        .Where(f => f != sessionId + ".jsonl" && f != sessionId + ".log.jsonl" && f != sessionId + ".usage")
        .ToArray();

    [Theory]
    [InlineData(Seed.None, false)]
    [InlineData(Seed.CodexExpired, false)]
    [InlineData(Seed.Own, true)]
    [InlineData(Seed.OwnExpired, true)]
    [InlineData(Seed.Codex, true)]
    public async Task Child_OnTheChatGptProfile_StartsOnlyWhenASignInCanBeTried_OtherwiseIsAnErrorResult(Seed seed, bool starts)
    {
        var handler = starts
            ? new Handler(Spawn(), Text("child done"), Text("parent done"))
            : new Handler(Spawn(), Text("parent done"));
        await using (var repl = await CreateAsync(handler, SignIn(seed)))
        {
            Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));
        }

        // A refused child is the Agent call's result in the parent's next request; nothing else is sent.
        Assert.Equal(starts ? ["parent-model", "gpt-6.3-astra", "parent-model"] : ["parent-model", "parent-model"],
            handler.Requests.Select(r => r.GetProperty("model").GetString()));
        string result = ToolResult(handler.Requests[^1]);
        if (starts)
        {
            Assert.Equal("child done", result);
        }
        else
        {
            Assert.StartsWith("error: ", result);
            Assert.Contains("codeninja login chatgpt", result);
        }

        string session = SessionFiles.Single(Sessions);
        Assert.Equal(starts, ChildFiles(SessionFiles.IdOf(session)).Length > 0);
        Assert.Equal(starts, SessionFiles.Events(session, "childSpawned").Count > 0);
        var usage = SessionFiles.Lines(Path.ChangeExtension(session, ".usage"));
        Assert.Equal(handler.Requests.Count, usage.Count);
        Assert.Equal(starts ? 1 : 0, usage.Count(call => call.GetProperty("agentId").ValueKind == JsonValueKind.String));
        // The check never refreshes, even an expired sign-in.
        Assert.Equal(0, _oauthNetwork.Count);
    }

    [Fact]
    public async Task Resume_OfASessionOnTheChatGptProfile_WithoutASignIn_IsRefused_AndWorksOnceSignedIn()
    {
        await using (var recorded = await CreateAsync(new Handler(Text("first")), SignIn(Seed.Own), profile: ChatGpt))
        {
            Assert.Equal(0, await recorded.RunOneShotAsync("hi"));
        }
        string path = SessionFiles.Single(Sessions);
        string id = SessionFiles.IdOf(path);
        string recordedText = File.ReadAllText(path);
        File.Delete(AuthFile);

        var handler = new Handler(Text("resumed"));
        var stderr = new StringWriter();
        await using (var repl = await CreateAsync(handler, SignIn(Seed.None), new OneShotTerminal(new StringWriter(), stderr)))
        {
            Assert.False(await repl.ResumeAsync(id, null));
            Assert.Contains("codeninja login chatgpt", stderr.ToString());
            // Naming the profile on a session recorded elsewhere is refused the same way.
            Assert.False(await repl.ResumeAsync(id, ChatGpt));
            Assert.Equal(recordedText, File.ReadAllText(path));

            // The REPL's one sign-in reads the files again, so a sign-in made meanwhile is found.
            _secrets.WriteOwn(AuthFile, FakeClock.Start.AddDays(-1));
            Assert.True(await repl.ResumeAsync(id, null), stderr.ToString());
            Assert.Equal(0, await repl.RunOneShotAsync("again"));
        }

        // The next turn continues the recorded session on its profile.
        var request = Assert.Single(handler.Requests);
        Assert.Equal("gpt-6.3-astra", request.GetProperty("model").GetString());
        Assert.Contains(request.GetProperty("messages").EnumerateArray(), m =>
            m.GetProperty("role").GetString() == "assistant" && m.TryGetProperty("content", out var content) && content.ToString() == "first");
        Assert.Equal([path], SessionFiles.All(Sessions));
        Assert.Equal("resumed", SessionFiles.Transcript(path)[^1].Text);
        Assert.Equal(0, _oauthNetwork.Count);
    }
}
