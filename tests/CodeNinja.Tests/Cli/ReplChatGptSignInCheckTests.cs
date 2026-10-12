using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Providers;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tests.Providers.ChatGpt;
using CodeNinja.Tests.Search;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The REPL's ChatGPT sign-in check where an unset <c>${VAR}</c> key is treated today (Story 14.3): child resolution,
/// Jev's <c>subagent.route</c> candidates, <c>/profile</c> and resume, on the built-in <c>chatgpt/gpt-6.1-sol</c>
/// profile. The REPL gets one sign-in over this test's own folders, with a clock that never moves and an OAuth client
/// without a network, so no developer folder is read and nothing is refreshed. Providers are fake handlers.
/// </summary>
public sealed class ReplChatGptSignInCheckTests : IDisposable
{
    private const string ChatGpt = BuiltInProfiles.ChatGptGpt61Sol;
    private const string NotSignedIn = "not signed in to ChatGPT; run codeninja login chatgpt";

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

    private static string Text(string content) => JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } });

    private static string Spawn(string? model) =>
        JsonSerializer.Serialize(new { choices = new[] { new { delta = new { tool_calls = new[]
        {
            new { index = 0, id = "spawn", type = "function", function = new { name = "Agent",
                arguments = model is null
                    ? JsonSerializer.Serialize(new { description = "fix typo", prompt = "fix the typo in README" })
                    : JsonSerializer.Serialize(new { description = "fix typo", prompt = "fix the typo in README", model }) } }
        } } } } });

    /// <summary>A key-signed parent and a cheaper profile, plus the built-in ChatGPT profile under its own name.</summary>
    private static Settings Settings(JevSettings? jev = null) => new(
        DefaultProfile: "parent",
        Profiles: new(StringComparer.OrdinalIgnoreCase)
        {
            ["parent"] = new(ModelId: "parent-model", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm",
                ReasoningEffort: "high"),
            ["cheap"] = new(ModelId: "cheap-model", Provider: new("https://example.com/v1", "key"), PromptVariant: "glm",
                ReasoningEffort: "medium"),
            [ChatGpt] = BuiltInProfiles.GetBuiltInProfiles()[ChatGpt]
        },
        Jev: jev ?? new JevSettings(ApiKey: ""));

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
    private async Task<Repl> CreateAsync(Handler handler, ChatGptSignIn signIn, ITerminal? terminal = null, Settings? settings = null,
        string profile = "parent", IJevClient? jev = null)
    {
        settings ??= Settings();
        return await Repl.CreateAsync(Project, settings, settings.Profiles![profile],
            terminal ?? new OneShotTerminal(new StringWriter(), new StringWriter()),
            new ReplOptions { SessionClientFactory = (p, ids) => new ChatCompletionsClient(new HttpClient(handler, disposeHandler: false), p,
                sessionCallIds: ids, disposeHttpClient: true),
            SessionFolder = Sessions, ProfileName = profile, UserHomeOverride = Home, JevClient = jev, ChatGptSignIn = signIn });
    }

    private static string ToolResult(JsonElement request) => request.GetProperty("messages").EnumerateArray()
        .Single(m => m.GetProperty("role").GetString() == "tool").GetProperty("content").GetString()!;

    private string[] ChildFiles(string sessionId) => Directory.GetFiles(Sessions, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(Sessions, f))
        .Where(f => f != sessionId + ".jsonl" && f != sessionId + ".log.jsonl")
        .ToArray();

    // ---- Children ----

    [Theory]
    [InlineData(Seed.None, "not signed in to ChatGPT; run codeninja login chatgpt")]
    [InlineData(Seed.CodexExpired, "run codeninja login chatgpt or refresh the sign-in through the Codex CLI")]
    public async Task Child_OnTheChatGptProfile_WithoutAUsableSignIn_IsAnErrorResult_AndNoChildStarts(Seed seed, string expected)
    {
        var handler = new Handler(Spawn(ChatGpt), Text("parent done"));
        await using var repl = await CreateAsync(handler, SignIn(seed));

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        // Two parent requests and nothing else: the second carries the refusal as the Agent call's result.
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("parent-model", r.GetProperty("model").GetString()));
        string result = ToolResult(handler.Requests[1]);
        Assert.StartsWith("error: ", result);
        Assert.EndsWith(expected, result);
        if (seed == Seed.None) Assert.Equal("error: " + NotSignedIn, result);
        Assert.Empty(ChildFiles(repl.Session.SessionId));
        Assert.Equal(0, _oauthNetwork.Count);
        // The session file is locked while the REPL is open.
        string path = repl.SessionFilePath;
        await repl.DisposeAsync();
        Assert.DoesNotContain("childSpawned", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(Seed.Own)]
    [InlineData(Seed.OwnExpired)]
    [InlineData(Seed.Codex)]
    public async Task Child_OnTheChatGptProfile_WithASignInToTry_Starts(Seed seed)
    {
        var handler = new Handler(Spawn(ChatGpt), Text("child done"), Text("parent done"));
        await using var repl = await CreateAsync(handler, SignIn(seed));

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        Assert.Equal(["parent-model", "gpt-6.1-sol", "parent-model"], handler.Requests.Select(r => r.GetProperty("model").GetString()));
        Assert.Equal("child done", ToolResult(handler.Requests[2]));
        Assert.NotEmpty(ChildFiles(repl.Session.SessionId));
        // The check never refreshes, even an expired own sign-in.
        Assert.Equal(0, _oauthNetwork.Count);
    }

    [Fact]
    public async Task Child_InheritingAChatGptParent_IsRefusedOnceTheSignInIsGone()
    {
        var signIn = SignIn(Seed.Own);
        var handler = new Handler(Spawn(model: null), Text("parent done"));
        await using var repl = await CreateAsync(handler, signIn, profile: ChatGpt);
        File.Delete(AuthFile);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        Assert.Equal("error: " + NotSignedIn, ToolResult(handler.Requests[1]));
        Assert.Empty(ChildFiles(repl.Session.SessionId));
    }

    // ---- Jev's subagent.route candidates ----

    [Theory]
    [InlineData(Seed.None, false)]
    [InlineData(Seed.CodexExpired, false)]
    [InlineData(Seed.Own, true)]
    [InlineData(Seed.OwnExpired, true)]
    [InlineData(Seed.Codex, true)]
    public async Task RouteCandidates_HoldTheChatGptProfile_OnlyWhenASignInCanBeTried(Seed seed, bool offered)
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal)
        {
            // Jev names the ChatGPT profile whether or not it was offered.
            ["profile"] = new("choice", Choice: ChatGpt, Confidence: 0.9),
            ["effort"] = new("score", Score: 0.0, Confidence: 0.9)
        };
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers));
        var jev = RecordingJevClient.Answering(new JevResult("jev-1.13.0", answers, raw.RootElement.Clone()));
        var handler = new Handler(Spawn(model: null), Text("child done"), Text("parent done"));
        await using var repl = await CreateAsync(handler, SignIn(seed), settings: Settings(new JevSettings(ApiKey: "", Enabled: true)), jev: jev);

        Assert.Equal(0, await repl.RunOneShotAsync("delegate it"));

        var route = Assert.Single(jev.Requests, r => r.Questions.Any(q => q.Id == "profile"));
        var choice = Assert.IsType<ChoiceQuestion>(route.Questions.Single(q => q.Id == "profile"));
        Assert.Equal(offered ? ["parent", "cheap", ChatGpt] : ["parent", "cheap"], choice.Options.Keys);
        if (offered) Assert.Equal("model gpt-6.1-sol, default reasoning effort high", choice.Options[ChatGpt]);

        // The child runs on the routed profile when it was offered, and on the parent's otherwise.
        Assert.Equal(offered ? "gpt-6.1-sol" : "parent-model", handler.Requests[1].GetProperty("model").GetString());
        Assert.Equal("child done", ToolResult(handler.Requests[2]));
        foreach (string secret in _secrets.All)
        {
            Assert.DoesNotContain(secret, route.State + JsonSerializer.Serialize(route.Questions));
        }
        Assert.Equal(0, _oauthNetwork.Count);
    }

    // ---- /profile ----

    [Fact]
    public async Task ProfileSwitch_WithoutASignIn_KeepsTheCurrentProfile_AndRecordsNoSwitch()
    {
        var handler = new Handler(Text("first"), Text("second"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateAsync(handler, SignIn(Seed.None),
            new ConsoleTerminal(new StringReader($"hi\n/profile {ChatGpt}\nagain\n/exit\n"), stdout, stderr));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Contains($"Cannot switch to profile '{ChatGpt}': {NotSignedIn}\n", stderr.ToString());
        Assert.Contains("Available profiles:", stdout.ToString());
        Assert.DoesNotContain("Switched to profile", stdout.ToString());
        Assert.Equal(["parent-model", "parent-model"], handler.Requests.Select(r => r.GetProperty("model").GetString()));
        string path = repl.SessionFilePath;
        await repl.DisposeAsync();
        Assert.DoesNotContain(ChatGpt, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(Seed.OwnExpired)]
    [InlineData(Seed.Codex)]
    public async Task ProfileSwitch_WithASignInToTry_Switches(Seed seed)
    {
        var handler = new Handler(Text("first"), Text("second"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateAsync(handler, SignIn(seed),
            new ConsoleTerminal(new StringReader($"hi\n/profile {ChatGpt}\nagain\n/exit\n"), stdout, stderr));

        Assert.Equal(0, await repl.RunAsync());

        Assert.DoesNotContain("Cannot switch", stderr.ToString());
        Assert.Contains($"Switched to profile '{ChatGpt}'", stdout.ToString());
        Assert.Equal(["parent-model", "gpt-6.1-sol"], handler.Requests.Select(r => r.GetProperty("model").GetString()));
        Assert.Equal(0, _oauthNetwork.Count);
    }

    // ---- Resume ----

    [Fact]
    public async Task Resume_OfASessionOnTheChatGptProfile_WithoutASignIn_IsRefused_AndWorksOnceSignedIn()
    {
        string id;
        await using (var recorded = await CreateAsync(new Handler(Text("first")), SignIn(Seed.Own), profile: ChatGpt))
        {
            Assert.Equal(0, await recorded.RunOneShotAsync("hi"));
            id = recorded.Session.SessionId;
        }
        File.Delete(AuthFile);

        var handler = new Handler(Text("resumed"));
        var stderr = new StringWriter();
        await using var repl = await CreateAsync(handler, SignIn(Seed.None), new OneShotTerminal(new StringWriter(), stderr));
        string ownSession = repl.Session.SessionId;

        Assert.False(await repl.ResumeAsync(id, null));
        Assert.Contains($"Cannot use profile '{ChatGpt}': {NotSignedIn}\n", stderr.ToString());
        Assert.Equal(ownSession, repl.Session.SessionId);

        // Naming the profile on a session recorded elsewhere is refused the same way.
        Assert.False(await repl.ResumeAsync(id, ChatGpt));

        // The REPL's one sign-in reads the files again, so a sign-in made meanwhile is found.
        _secrets.WriteOwn(AuthFile, FakeClock.Start.AddDays(-1));
        Assert.True(await repl.ResumeAsync(id, null), stderr.ToString());
        Assert.Equal(id, repl.Session.SessionId);
        Assert.Equal(0, _oauthNetwork.Count);
    }
}
