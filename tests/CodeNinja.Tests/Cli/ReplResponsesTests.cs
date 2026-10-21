using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Hooks;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tests.Providers;
using CodeNinja.Tests.Providers.ChatGpt;
using CodeNinja.Tests.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The Responses protocol client through the REPL (Story 14.2): <see cref="Repl.CreateDefaultClient"/> over recorded
/// streams and a sign-in seeded in a temp folder. It covers the signed tool loop and its replayed items, resume on the
/// same and on another origin, a failed stream, and that no token reaches the session folder, the terminal or Jev. No
/// request leaves the process and no developer folder is read.
/// </summary>
public sealed class ReplResponsesTests : IDisposable
{
    private const string AskOutput =
        "{\"hookSpecificOutput\":{\"permissionDecision\":\"ask\",\"permissionDecisionReason\":\"Confirm read\"}}";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-responses-").FullName;
    private readonly SeededSecrets _secrets = new();

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "xdg");
    private string AuthFile => Path.Combine(_root, "state", "codeninja", "auth.json");
    private string CodexHome => Path.Combine(_root, "codex");

    public ReplResponsesTests()
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "a.txt"), "alpha\n");
        File.WriteAllText(Path.Combine(Project, "b.txt"), "beta\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Settings CreateSettings(JevSettings? jev = null, HookSettings? hooks = null) => new(
        DefaultProfile: "sub",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["sub"] = Subscription("gpt-fixture"),
            ["other-model"] = Subscription("gpt-other"),
            ["other-protocol"] = new Profile(ModelId: "gpt-fixture", Provider: new ProviderSettings("https://chatgpt.com/backend-api/codex", "sk-fixture-key"),
                PromptVariant: "glm")
        },
        Tools: new ToolSettings(MaxIterations: 6),
        Hooks: hooks,
        Jev: jev ?? new JevSettings(ApiKey: ""));

    private static Profile Subscription(string model) => new(ModelId: model,
        Provider: new ProviderSettings(Auth: ProviderSettings.ChatGptAuth), Protocol: "responses", ReasoningEffort: "medium",
        PromptVariant: "glm");

    /// <summary>A sign-in over this test's own folders; its OAuth client has no network, and the clock never moves.</summary>
    private ChatGptSignIn SignIn()
    {
        if (!File.Exists(AuthFile)) _secrets.WriteOwn(AuthFile, FakeClock.Start.AddHours(1));
        return new ChatGptSignIn(new ChatGptCredentialStore(AuthFile), CodexHome,
            new ChatGptOAuth(new HttpClient(new UnreachableHandler())), new FakeClock());
    }

    /// <summary>The seeded access token: the second secret <see cref="SeededSecrets.WriteOwn"/> records.</summary>
    private string AccessToken => _secrets.Own[1];

    private async Task<Repl> CreateReplAsync(ResponsesHandler handler, string input, StringWriter? stdout = null, StringWriter? stderr = null,
        Settings? settings = null, IDecisionEngine? jev = null, IHookProcessExecutor? hooks = null)
    {
        settings ??= CreateSettings();
        var signIn = SignIn();
        return await TestRepl.CreateAsync(Project, settings, settings.Profiles!["sub"],
            new ConsoleTerminal(new StringReader(input), stdout ?? new StringWriter(), stderr ?? new StringWriter()),
            new ReplOptions { SessionFolder = Sessions, ProfileName = "sub", HookExecutor = hooks,
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, handler, signIn),
            UserHomeOverride = Home, XdgConfigHomeOverride = Xdg, DecisionEngine = jev,
            // The same sign-in for the REPL's own checks (resume, /profile, children, route candidates), so they read
            // this test's folders and never the developer's.
            ChatGptSignIn = signIn });
    }

    private string Stream(string name) => ResponsesFixtures.Read(name, Project);

    private string[] ToolLoop() => [Stream("tool-loop-1"), Stream("tool-loop-2"), Stream("tool-loop-3")];

    /// <summary>A Chat Completions stream with one text chunk, for the profile that speaks that protocol.</summary>
    private static string ChatCompletionsAnswer(string text) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }, TestJson.Options) + "\n\ndata: [DONE]\n\n";

    private List<JsonElement> ProviderLines(string sessionId) =>
        File.ReadLines(Path.Combine(Sessions, sessionId + ".log.jsonl"))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(e => e.GetProperty("kind").GetString() == "provider")
            .ToList();

    /// <summary>The four reasoning items the tool loop's three streams carry, in order.</summary>
    private static List<JsonElement> ToolLoopReasoningItems() =>
        [.. ResponsesFixtures.ReasoningItems("tool-loop-1"), .. ResponsesFixtures.ReasoningItems("tool-loop-2"), .. ResponsesFixtures.ReasoningItems("tool-loop-3")];

    private static void AssertSameItems(IReadOnlyList<JsonElement> expected, IReadOnlyList<JsonElement> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.True(JsonElement.DeepEquals(expected[i], actual[i]), $"item {i} is {actual[i].GetRawText()}");
        }
    }

    /// <summary>The reasoning items one recorded assistant message keeps as its protected data.</summary>
    private static List<JsonElement> StoredItems(ChatMessage message)
    {
        using var stored = JsonDocument.Parse(message.Contents.OfType<TextReasoningContent>().Single().ProtectedData!);
        return stored.RootElement.EnumerateArray().Select(item => item.Clone()).ToList();
    }

    /// <summary>Runs the three-step tool loop to its end and returns the session file.</summary>
    private async Task<string> RecordToolLoopSessionAsync()
    {
        var handler = ResponsesHandler.Streams(ToolLoop());
        await using (var repl = await CreateReplAsync(handler, "read both files\n/exit\n"))
        {
            Assert.Equal(0, await repl.RunAsync());
        }
        Assert.Equal(3, handler.Requests.Count);
        return SessionFiles.Single(Sessions);
    }

    /// <summary>Asks about every call (PreToolUse <c>ask</c>), so the ask brake consults Jev.</summary>
    private sealed class AskHooks : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new HookProcessOutput(0, AskOutput, string.Empty, false, TimeSpan.FromMilliseconds(1)));
    }

    // ---- The tool loop ----

    [Fact]
    public async Task ToolLoop_ThreeRecordedStreams_SendsThreeSignedRequests_EachCarryingTheEarlierItems()
    {
        var handler = ResponsesHandler.Streams(ToolLoop());
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(handler, "read both files\n/exit\n", stdout, stderr))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        // No error; the context meter got the last request's input tokens from the usage the client reported.
        Assert.DoesNotContain("Error", stderr.ToString());
        Assert.Contains("context 1.4k", stderr.ToString());
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            // Signed with the seeded sign-in's access token.
            Assert.Equal("Bearer " + AccessToken, request.Headers["Authorization"]);
            var body = request.Json();
            Assert.Equal("gpt-fixture", body.GetProperty("model").GetString());
            // The system prompt travels as instructions, never as an input item.
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("instructions").GetString()));
            Assert.DoesNotContain(request.Input("message"), m => m.GetProperty("role").GetString() == "system");
        });

        var reasoning = ToolLoopReasoningItems();

        // Request 1: only the user's message.
        Assert.Equal(["message"], handler.Requests[0].Input().Select(i => i.GetProperty("type").GetString()));

        // Request 2: step 1's reasoning item, its call and that call's output.
        var second = handler.Requests[1].Input();
        Assert.Equal(["message", "reasoning", "function_call", "function_call_output"], second.Select(i => i.GetProperty("type").GetString()));
        AssertSameItems([reasoning[0]], [second[1]]);
        Assert.Equal("call_fixture_read_a", second[2].GetProperty("call_id").GetString());
        Assert.Equal("Read", second[2].GetProperty("name").GetString());
        Assert.Equal("call_fixture_read_a", second[3].GetProperty("call_id").GetString());
        Assert.Contains("alpha", second[3].GetProperty("output").GetString());

        // Request 3: both earlier steps, each with its reasoning before its text and call.
        var third = handler.Requests[2].Input();
        Assert.Equal(
            ["message", "reasoning", "function_call", "function_call_output", "reasoning", "message", "function_call", "function_call_output"],
            third.Select(i => i.GetProperty("type").GetString()));
        AssertSameItems([reasoning[0], reasoning[1]], [third[1], third[4]]);
        Assert.Equal("assistant", third[5].GetProperty("role").GetString());
        Assert.Equal("Reading b.txt next.", third[5].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("call_fixture_read_b", third[6].GetProperty("call_id").GetString());
        Assert.Equal("call_fixture_read_b", third[7].GetProperty("call_id").GetString());
        Assert.Contains("beta", third[7].GetProperty("output").GetString());

        // No readable reasoning text is ever sent on this protocol.
        Assert.All(handler.Requests, r => Assert.DoesNotContain("reasoning_content", r.Body));

        // Three assistant units, each with its own protected reasoning and the client's origin.
        string path = SessionFiles.Single(Sessions);
        var transcript = SessionFiles.Transcript(path);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant],
            transcript.Select(m => m.Role));
        var assistants = transcript.Where(m => m.Role == ChatRole.Assistant).ToList();
        Assert.Equal("a.txt says alpha and b.txt says beta.", assistants[2].Text);
        Assert.All(assistants, m =>
        {
            Assert.Equal("chatgpt|gpt-fixture|responses", m.AdditionalProperties!["cn.origin"]?.ToString());
            Assert.False(string.IsNullOrEmpty(m.Contents.OfType<TextReasoningContent>().Single().ProtectedData));
        });
        AssertSameItems([reasoning[2], reasoning[3]], StoredItems(assistants[2]));

        // One provider line per request, with the token counts each stream reported.
        var lines = ProviderLines(SessionFiles.IdOf(path));
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.Equal("ok", l.GetProperty("outcome").GetString()));
        Assert.All(lines, l => Assert.Equal("gpt-fixture", l.GetProperty("model").GetString()));
        Assert.Equal(["tool_calls", "tool_calls", "stop"], lines.Select(l => l.GetProperty("finishReason").GetString()));
        Assert.Equal([1200L, 1300L, 1400L], lines.Select(l => l.GetProperty("inputTokens").GetInt64()));
        Assert.Equal([0L, 1152L, 1280L], lines.Select(l => l.GetProperty("cachedInputTokens").GetInt64()));
        Assert.Equal([48L, 40L, 24L], lines.Select(l => l.GetProperty("outputTokens").GetInt64()));
        Assert.Equal([32L, 16L, 8L], lines.Select(l => l.GetProperty("reasoningTokens").GetInt64()));

        // The terminal showed the reasoning and the answer.
        string output = stdout.ToString();
        Assert.Contains("The user wants both files. ", output);
        Assert.Contains("Reading b.txt next.", output);
        Assert.Contains("a.txt says alpha and b.txt says beta.", output);
        Assert.DoesNotContain("gAAAAAB", output);
    }

    // ---- Resume (AD-3) ----

    [Fact]
    public async Task Resume_SameProfile_FirstRequestCarriesEveryStoredReasoningItemUnchanged()
    {
        string path = await RecordToolLoopSessionAsync();
        var handler = ResponsesHandler.Streams(Stream("resumed-turn"));
        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(handler, "and now?\n/exit\n", stderr: stderr))
        {
            Assert.True(await repl.ResumeAsync(SessionFiles.IdOf(path), null), stderr.ToString());
            Assert.Equal(0, await repl.RunAsync());
        }

        var request = Assert.Single(handler.Requests);
        AssertSameItems(ToolLoopReasoningItems(), request.Input("reasoning"));
        Assert.Equal(
            ["message", "reasoning", "function_call", "function_call_output", "reasoning", "message", "function_call", "function_call_output",
                "reasoning", "reasoning", "message", "message"],
            request.Input().Select(i => i.GetProperty("type").GetString()));

        // The resumed turn's answer and its own reasoning item are stored like the others, in the same file.
        var last = SessionFiles.Transcript(path)[^1];
        Assert.Equal("Still alpha and beta.", last.Text);
        AssertSameItems(ResponsesFixtures.ReasoningItems("resumed-turn"), StoredItems(last));
    }

    [Theory]
    [InlineData("other-model")]
    [InlineData("other-protocol")]
    public async Task Resume_OnAnotherOrigin_SendsNoReasoningItemAndNoEncryptedContent(string profile)
    {
        string path = await RecordToolLoopSessionAsync();
        var handler = ResponsesHandler.Streams(profile == "other-protocol" ? ChatCompletionsAnswer("ok") : Stream("answer"));
        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(handler, "and now?\n/exit\n", stderr: stderr))
        {
            Assert.True(await repl.ResumeAsync(SessionFiles.IdOf(path), profile), stderr.ToString());
            Assert.Equal(0, await repl.RunAsync());
        }

        var request = Assert.Single(handler.Requests);
        Assert.DoesNotContain("gAAAAAB", request.Body);
        Assert.DoesNotContain("The user wants both files.", request.Body);
        if (profile == "other-protocol")
        {
            // Chat Completions: no reasoning_content and no encrypted data.
            Assert.EndsWith("/chat/completions", request.Uri.AbsolutePath);
            Assert.DoesNotContain("reasoning_content", request.Body);
            Assert.DoesNotContain("encrypted_content", request.Body);
        }
        else
        {
            Assert.EndsWith("/responses", request.Uri.AbsolutePath);
            Assert.Empty(request.Input("reasoning"));
            Assert.DoesNotContain("encrypted_content", request.Json().GetProperty("input").GetRawText());
            // The calls, their outputs and the answer text are still replayed.
            Assert.Equal(2, request.Input("function_call").Count);
            Assert.Equal(2, request.Input("function_call_output").Count);
            Assert.Equal("gpt-other", request.Json().GetProperty("model").GetString());
        }

        // AD-3: only the in-memory history is stripped; the session file keeps what the first profile stored.
        Assert.Contains("gAAAAAB-fixture-encrypted-reasoning-loop-1", LockedFile.Read(path));
    }

    // ---- Stream failures ----

    [Theory]
    [InlineData("failed", "context_length_exceeded")]
    [InlineData("truncated", "terminal event")]
    public async Task StreamFailure_FailsTheTurn_WithoutARetry_AndCommitsNoAssistantMessage(string fixture, string reason)
    {
        var handler = ResponsesHandler.Streams(Stream(fixture));
        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(handler, "go\n/exit\n", stderr: stderr))
        {
            await repl.RunAsync();
        }

        Assert.Single(handler.Requests);
        Assert.Contains("Error: ", stderr.ToString());
        Assert.Contains(reason, stderr.ToString());
        string path = SessionFiles.Single(Sessions);
        Assert.DoesNotContain(SessionFiles.Transcript(path), m => m.Role == ChatRole.Assistant);
        var line = Assert.Single(ProviderLines(SessionFiles.IdOf(path)));
        Assert.Equal("error", line.GetProperty("outcome").GetString());
    }

    // ---- Secrets ----

    [Fact]
    public async Task SecretScan_NoTokenInTheSessionFolder_TheTerminalOutput_OrAJevRequest()
    {
        // The Codex CLI has a sign-in too; CodeNinja's own wins, and neither may leak.
        _secrets.WriteCodex(CodexHome, FakeClock.Start.AddHours(1));

        // Every Read is asked about, so the ask brake sends Jev the call and its input.
        var jev = new RecordingDecisionEngine((_, questions, _) =>
        {
            var answers = new Dictionary<string, DecisionAnswer>(StringComparer.Ordinal);
            foreach (var hazard in AskBrakePoint.Hazards.Where(h => questions.Any(q => q.Id == h.Id)))
                answers[hazard.Id] = new DecisionAnswer("noul", Noul: 0.05);
            using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers, TestJson.Options));
            return Task.FromResult(new DecisionResult("jev-1.13.0", answers, raw.RootElement.Clone()));
        });
        var settings = CreateSettings(
            jev: new JevSettings(ApiKey: "", Enabled: true),
            hooks: new HookSettings(PreToolUse: [new(Matcher: "Read", Hooks: [new(Command: "gate")])]));

        // A full tool loop, then a turn the endpoint rejects with a body that echoes the token back.
        var handler = ResponsesHandler.Streams(ToolLoop());
        handler.Enqueue(() => ResponsesHandler.Status(401, "{\"detail\":\"token " + AccessToken + " was revoked\"}"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using (var repl = await CreateReplAsync(handler, "read both files\nand again\n/exit\n", stdout, stderr, settings: settings,
                   jev: jev, hooks: new AskHooks()))
        {
            await repl.RunAsync();
        }

        // The run did use the sign-in, did reach Jev and did write its session files.
        string sessionId = SessionFiles.IdOf(SessionFiles.Single(Sessions));
        Assert.Equal(4, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("Bearer " + AccessToken, r.Headers["Authorization"]));
        Assert.Contains(jev.Requests, r => r.Questions.Any(q => q.Id == "dataLoss"));
        Assert.Contains("HTTP 401", stderr.ToString());
        var files = Directory.GetFiles(Sessions, "*", SearchOption.AllDirectories);
        Assert.Contains(files, f => Path.GetFileName(f) == sessionId + ".jsonl");
        Assert.Contains(files, f => Path.GetFileName(f) == sessionId + ".log.jsonl");

        var secrets = _secrets.All.ToList();
        Assert.Equal(6, secrets.Count);
        Assert.Contains(AccessToken, secrets);
        string jevText = string.Join("\n", jev.Requests.Select(r => r.State + "\n" + JsonSerializer.Serialize(r.Questions, TestJson.Options)));
        string terminal = stdout.ToString() + "\n" + stderr;
        foreach (string secret in secrets)
        {
            Assert.All(files, f => Assert.DoesNotContain(secret, File.ReadAllText(f)));
            Assert.DoesNotContain(secret, terminal);
            Assert.DoesNotContain(secret, jevText);
        }

        // Nothing but the encrypted reasoning the provider returned is stored for it: the token is not in a request
        // body either, only in the Authorization header.
        Assert.All(handler.Requests, r => Assert.DoesNotContain(AccessToken, r.Body));
    }
}
