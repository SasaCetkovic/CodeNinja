using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Jev;
using CodeNinja.Providers;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tests.Providers;
using CodeNinja.Tests.Providers.ChatGpt;
using CodeNinja.Tests.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The Responses protocol client through the REPL (Story 14.2): <see cref="Repl.CreateDefaultClient"/> over recorded
/// streams and a sign-in seeded in a temp folder. No request leaves the process and no developer folder is read.
/// </summary>
public sealed class ReplResponsesTests : IDisposable
{
    private const string Endpoint = "https://chatgpt.com/backend-api/codex/responses";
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

    private static Settings CreateSettings(int? maxRepairs = null, JevSettings? jev = null, HookSettings? hooks = null) => new(
        DefaultProfile: "sub",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["sub"] = Subscription("gpt-fixture"),
            ["other-model"] = Subscription("gpt-other"),
            ["other-provider"] = new Profile(ModelId: "gpt-fixture", Provider: new ProviderSettings("https://api.example.com/v1", "sk-fixture-key"),
                Protocol: "responses", PromptVariant: "glm"),
            ["other-protocol"] = new Profile(ModelId: "gpt-fixture", Provider: new ProviderSettings("https://chatgpt.com/backend-api/codex", "sk-fixture-key"),
                PromptVariant: "glm")
        },
        Providers: maxRepairs == null ? null : new ProvidersSettings(maxRepairs),
        Tools: new ToolSettings(MaxIterations: 6),
        Hooks: hooks,
        Jev: jev ?? new JevSettings(ApiKey: ""));

    private static Profile Subscription(string model) => new(ModelId: model,
        Provider: new ProviderSettings(Auth: ProviderSettings.ChatGptAuth), Protocol: "responses", ReasoningEffort: "medium",
        PromptVariant: "glm");

    /// <summary>A sign-in over this test's own folders; its OAuth client has no network, and the clock never moves.</summary>
    private ChatGptSignIn SignIn(bool signedIn = true, Action<string>? warn = null)
    {
        if (signedIn && !File.Exists(AuthFile)) _secrets.WriteOwn(AuthFile, FakeClock.Start.AddHours(1));
        return new ChatGptSignIn(new ChatGptCredentialStore(AuthFile), CodexHome,
            new ChatGptOAuth(new HttpClient(new UnreachableHandler())), new FakeClock(), warn);
    }

    /// <summary>The seeded access token: the second secret <see cref="SeededSecrets.WriteOwn"/> records.</summary>
    private string AccessToken => _secrets.Own[1];

    private async Task<Repl> CreateReplAsync(ResponsesHandler handler, string input, StringWriter? stdout = null, StringWriter? stderr = null,
        string profile = "sub", Settings? settings = null, ChatGptSignIn? signIn = null, IJevClient? jev = null,
        IHookProcessExecutor? hooks = null)
    {
        settings ??= CreateSettings();
        signIn ??= SignIn();
        return await Repl.CreateAsync(Project, settings, settings.Profiles![profile],
            new ConsoleTerminal(new StringReader(input), stdout ?? new StringWriter(), stderr ?? new StringWriter()),
            new ReplOptions { SessionFolder = Sessions, ProfileName = profile, HookExecutor = hooks,
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, handler, signIn),
            UserHomeOverride = Home, XdgConfigHomeOverride = Xdg, JevClient = jev,
            // The same sign-in for the REPL's own checks (resume, /profile, children, route candidates), so they read
            // this test's folders and never the developer's.
            ChatGptSignIn = signIn });
    }

    private string Stream(string name) => ResponsesFixtures.Read(name, Project);

    private string[] ToolLoop() => [Stream("tool-loop-1"), Stream("tool-loop-2"), Stream("tool-loop-3")];

    /// <summary>A Chat Completions stream with one text chunk, for the profile that speaks that protocol.</summary>
    private static string ChatCompletionsAnswer(string text) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = text } } } }) + "\n\ndata: [DONE]\n\n";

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

    /// <summary>Runs the three-step tool loop to its end and returns the session's id.</summary>
    private async Task<string> RecordToolLoopSessionAsync()
    {
        var handler = ResponsesHandler.Streams(ToolLoop());
        await using var repl = await CreateReplAsync(handler, "read both files\n/exit\n");
        Assert.Equal(0, await repl.RunAsync());
        Assert.Equal(3, handler.Requests.Count);
        return repl.Session.SessionId;
    }

    // ---- The tool loop ----

    [Fact]
    public async Task ToolLoop_ThreeRecordedStreams_SendsThreeSignedRequests_EachCarryingTheEarlierItems()
    {
        var handler = ResponsesHandler.Streams(ToolLoop());
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "read both files\n/exit\n", stdout, stderr);

        Assert.Equal(0, await repl.RunAsync());

        // No error; the context meter got the last request's input tokens from the usage the client reported.
        Assert.DoesNotContain("Error", stderr.ToString());
        Assert.Contains("context 1.4k", stderr.ToString());
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(Endpoint, request.Uri.AbsoluteUri);
            Assert.Equal("Bearer " + AccessToken, request.Headers["Authorization"]);
            Assert.Equal("acct-own", request.Headers["ChatGPT-Account-ID"]);
            Assert.Equal("text/event-stream", request.Headers["Accept"]);
            Assert.Equal("codex_cli_rs", request.Headers["originator"]);
            Assert.StartsWith("codeninja/", request.Headers["User-Agent"]);
            Assert.Equal(handler.Requests[0].Headers["session-id"], request.Headers["session-id"]);

            var body = request.Json();
            Assert.Equal("gpt-fixture", body.GetProperty("model").GetString());
            Assert.True(body.GetProperty("stream").GetBoolean());
            Assert.False(body.GetProperty("store").GetBoolean());
            Assert.Equal("""["reasoning.encrypted_content"]""", body.GetProperty("include").GetRawText());
            Assert.Equal("""{"effort":"medium","summary":"auto"}""", body.GetProperty("reasoning").GetRawText());
            Assert.Equal("auto", body.GetProperty("tool_choice").GetString());
            Assert.True(body.GetProperty("parallel_tool_calls").GetBoolean());
            Assert.Equal(request.Headers["session-id"], body.GetProperty("prompt_cache_key").GetString());
            Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("instructions").GetString()));
            Assert.Contains(body.GetProperty("tools").EnumerateArray(), t =>
                t.GetProperty("type").GetString() == "function" && t.GetProperty("name").GetString() == "Read" &&
                !t.GetProperty("strict").GetBoolean());
            Assert.False(body.TryGetProperty("previous_response_id", out _));
            // The system prompt travels as instructions, never as an input item.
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
        var transcript = repl.Session.Transcript;
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant],
            transcript.Select(m => m.Role));
        var assistants = transcript.Where(m => m.Role == ChatRole.Assistant).ToList();
        Assert.Equal("a.txt says alpha and b.txt says beta.", assistants[2].Text);
        Assert.All(assistants, m =>
        {
            Assert.Equal("chatgpt|gpt-fixture|responses", m.AdditionalProperties!["cn.origin"]?.ToString());
            Assert.False(string.IsNullOrEmpty(m.Contents.OfType<TextReasoningContent>().Single().ProtectedData));
        });
        using (var last = JsonDocument.Parse(assistants[2].Contents.OfType<TextReasoningContent>().Single().ProtectedData!))
        {
            AssertSameItems([reasoning[2], reasoning[3]], last.RootElement.EnumerateArray().ToList());
        }

        // One provider line per request, with the token counts each stream reported.
        var lines = ProviderLines(repl.Session.SessionId);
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

    /// <summary>Records each PreToolUse hook run; the hook allows every call.</summary>
    private sealed class RecordingHooks(Action onToolUse, string output = "") : IHookProcessExecutor
    {
        public Task<HookProcessOutput> ExecuteAsync(string command, string cwd, string stdinPayload, int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            onToolUse();
            return Task.FromResult(new HookProcessOutput(0, output, string.Empty, false, TimeSpan.FromMilliseconds(1)));
        }
    }

    [Fact]
    public async Task ToolLoop_TextAndReasoningAppearAsTheyStream_AndEachToolRunsOnlyAfterItsStreamEnded()
    {
        const string terminalEvent = "event: response.completed";
        var stdout = new StringWriter();
        var order = new List<string>();
        var shown = new List<string>();

        // Each of the first two streams stops before its terminal event. The rest is handed over only once the client
        // has consumed everything before it, and that moment records what the terminal has shown so far.
        Func<HttpResponseMessage> Held(string name, int step) => () =>
        {
            string sse = Stream(name);
            int split = sse.IndexOf(terminalEvent, StringComparison.Ordinal);
            Assert.True(split > 0);
            return ResponsesHandler.Sse(new PartStream(sse[..split], sse[split..])
            {
                BeforePart = _ =>
                {
                    lock (order)
                    {
                        order.Add("stream " + step + " still open");
                        shown.Add(stdout.ToString());
                    }
                }
            });
        };
        var handler = new ResponsesHandler(Held("tool-loop-1", 1), Held("tool-loop-2", 2), () => ResponsesHandler.Sse(Stream("tool-loop-3")));
        var hooks = new RecordingHooks(() =>
        {
            lock (order) order.Add("tool");
        });
        var settings = CreateSettings(hooks: new HookSettings(PreToolUse: [new(Matcher: "Read", Hooks: [new(Command: "gate")])]));
        await using var repl = await CreateReplAsync(handler, "read both files\n/exit\n", stdout, settings: settings, hooks: hooks);

        Assert.Equal(0, await repl.RunAsync());

        // Each stream was still open when its text was already on the terminal, and its tool had not started.
        Assert.Equal(["stream 1 still open", "tool", "stream 2 still open", "tool"], order);
        Assert.Contains("The user wants both files. ", shown[0]);
        Assert.Contains("Then b.txt.", shown[0]);
        Assert.DoesNotContain("a.txt says alpha. Now b.txt.", shown[0]);
        Assert.Contains("a.txt says alpha. Now b.txt.", shown[1]);
        Assert.Contains("Reading b.txt next.", shown[1]);
        Assert.DoesNotContain("a.txt says alpha and b.txt says beta.", shown[1]);
        Assert.Contains("a.txt says alpha and b.txt says beta.", stdout.ToString());
    }

    // ---- Resume and profile switches (AD-3) ----

    [Fact]
    public async Task Resume_SameProfile_FirstRequestCarriesEveryStoredReasoningItemUnchanged()
    {
        string id = await RecordToolLoopSessionAsync();
        var handler = ResponsesHandler.Streams(Stream("resumed-turn"));
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "and now?\n/exit\n", stderr: stderr);

        Assert.True(await repl.ResumeAsync(id, null), stderr.ToString());
        Assert.Equal(0, await repl.RunAsync());

        var request = Assert.Single(handler.Requests);
        AssertSameItems(ToolLoopReasoningItems(), request.Input("reasoning"));
        Assert.Equal(
            ["message", "reasoning", "function_call", "function_call_output", "reasoning", "message", "function_call", "function_call_output",
                "reasoning", "reasoning", "message", "message"],
            request.Input().Select(i => i.GetProperty("type").GetString()));
        Assert.Equal("Still alpha and beta.", repl.Session.Transcript[^1].Text);

        // The resumed turn's own reasoning item is stored like the others.
        using var stored = JsonDocument.Parse(repl.Session.Transcript[^1].Contents.OfType<TextReasoningContent>().Single().ProtectedData!);
        AssertSameItems(ResponsesFixtures.ReasoningItems("resumed-turn"), stored.RootElement.EnumerateArray().ToList());
    }

    [Theory]
    [InlineData("other-model")]
    [InlineData("other-provider")]
    [InlineData("other-protocol")]
    public async Task Resume_OnAnotherOrigin_SendsNoReasoningItemAndNoEncryptedContent(string profile)
    {
        string id = await RecordToolLoopSessionAsync();
        var handler = ResponsesHandler.Streams(profile == "other-protocol" ? ChatCompletionsAnswer("ok") : Stream("answer"));
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "and now?\n/exit\n", stderr: stderr);

        Assert.True(await repl.ResumeAsync(id, profile), stderr.ToString());
        Assert.Equal(0, await repl.RunAsync());

        AssertNoReasoningSent(Assert.Single(handler.Requests), profile);

        // AD-3: only the in-memory history is stripped; the session file keeps what the first profile stored.
        string path = repl.SessionFilePath;
        await repl.DisposeAsync();
        Assert.Contains("gAAAAAB-fixture-encrypted-reasoning-loop-1", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("other-model")]
    [InlineData("other-provider")]
    [InlineData("other-protocol")]
    public async Task ProfileSwitch_ToAnotherOriginMidSession_SendsNoReasoning_AndSwitchingBackSendsItAgain(string profile)
    {
        var handler = ResponsesHandler.Streams(
        [
            .. ToolLoop(),
            profile == "other-protocol" ? ChatCompletionsAnswer("ok") : Stream("answer"),
            Stream("resumed-turn")
        ]);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, $"read both files\n/profile {profile}\nand now?\n/profile sub\nand again?\n/exit\n", stdout, stderr);

        Assert.Equal(0, await repl.RunAsync());

        Assert.DoesNotContain("Error", stderr.ToString());
        Assert.Contains($"Switched to profile '{profile}'", stdout.ToString());
        Assert.Equal(5, handler.Requests.Count);

        // /profile does not strip the history, so this is the target client's own origin check.
        AssertNoReasoningSent(handler.Requests[3], profile);

        // Back on the first profile, its reasoning items go out again, and nothing of the other origin's turn does.
        AssertSameItems(ToolLoopReasoningItems(), handler.Requests[4].Input("reasoning"));
        Assert.Equal(Endpoint, handler.Requests[4].Uri.AbsoluteUri);
    }

    private void AssertNoReasoningSent(ResponsesRequest request, string profile)
    {
        Assert.DoesNotContain("gAAAAAB", request.Body);
        Assert.DoesNotContain("The user wants both files.", request.Body);
        if (profile == "other-protocol")
        {
            // Chat Completions: no reasoning_content and no encrypted data.
            Assert.EndsWith("/chat/completions", request.Uri.AbsolutePath);
            Assert.DoesNotContain("reasoning_content", request.Body);
            Assert.DoesNotContain("encrypted_content", request.Body);
            Assert.Equal("Bearer sk-fixture-key", request.Headers["Authorization"]);
            return;
        }

        Assert.EndsWith("/responses", request.Uri.AbsolutePath);
        Assert.Empty(request.Input("reasoning"));
        Assert.DoesNotContain("encrypted_content", request.Json().GetProperty("input").GetRawText());
        // The calls, their outputs and the answer text are still replayed.
        Assert.Equal(2, request.Input("function_call").Count);
        Assert.Equal(2, request.Input("function_call_output").Count);
        Assert.Equal(profile == "other-model" ? "gpt-other" : "gpt-fixture", request.Json().GetProperty("model").GetString());
    }

    // ---- Repair, call ids ----

    [Fact]
    public async Task MalformedCall_IsRepairedByTheUnchangedRepairDecorator()
    {
        var handler = ResponsesHandler.Streams(Stream("malformed-call"), Stream("malformed-call-repair"), Stream("answer"));
        var stdout = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "read a.txt\n/exit\n", stdout);

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("↻ retrying:", stdout.ToString());

        // The malformed attempt is discarded: only the repaired call is committed, and only it is answered.
        var transcript = repl.Session.Transcript;
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant], transcript.Select(m => m.Role));
        Assert.Equal("call_fixture_repaired", transcript[1].Contents.OfType<FunctionCallContent>().Single().CallId);
        Assert.Equal("a.txt says alpha.", transcript[3].Text);

        var last = handler.Requests[2];
        Assert.Equal("call_fixture_repaired", Assert.Single(last.Input("function_call")).GetProperty("call_id").GetString());
        var output = Assert.Single(last.Input("function_call_output"));
        Assert.Equal("call_fixture_repaired", output.GetProperty("call_id").GetString());
        Assert.Contains("alpha", output.GetProperty("output").GetString());
        AssertSameItems(ResponsesFixtures.ReasoningItems("malformed-call-repair"), last.Input("reasoning"));

        // Every attempt is its own provider line.
        Assert.Equal(3, ProviderLines(repl.Session.SessionId).Count);
    }

    [Fact]
    public async Task MalformedCall_WithNoRepairsLeft_IsAnsweredAsAnInvalidToolCall()
    {
        var handler = ResponsesHandler.Streams(Stream("malformed-call"), Stream("answer"));
        await using var repl = await CreateReplAsync(handler, "read a.txt\n/exit\n", settings: CreateSettings(maxRepairs: 0));

        Assert.Equal(0, await repl.RunAsync());

        Assert.Equal(2, handler.Requests.Count);
        var call = Assert.Single(handler.Requests[1].Input("function_call"));
        Assert.Equal("call_fixture_malformed", call.GetProperty("call_id").GetString());
        var output = Assert.Single(handler.Requests[1].Input("function_call_output"));
        Assert.Equal("call_fixture_malformed", output.GetProperty("call_id").GetString());
        Assert.StartsWith("error:", output.GetProperty("output").GetString());
    }

    [Fact]
    public async Task ReusedCallId_IsReplacedByANewId_AndItsOutputUsesTheNewId()
    {
        var handler = ResponsesHandler.Streams(Stream("tool-loop-1"), Stream("answer"), Stream("tool-loop-1"), Stream("answer"));
        await using var repl = await CreateReplAsync(handler, "read a.txt\nread it again\n/exit\n");

        Assert.Equal(0, await repl.RunAsync());

        var callIds = repl.Session.Transcript.SelectMany(m => m.Contents.OfType<FunctionCallContent>()).Select(c => c.CallId).ToList();
        Assert.Equal(2, callIds.Count);
        Assert.Equal("call_fixture_read_a", callIds[0]);
        Assert.NotEqual("call_fixture_read_a", callIds[1]);
        Assert.False(string.IsNullOrWhiteSpace(callIds[1]));

        var last = handler.Requests[3];
        Assert.Equal(callIds, last.Input("function_call").Select(c => c.GetProperty("call_id").GetString()));
        Assert.Equal(callIds, last.Input("function_call_output").Select(c => c.GetProperty("call_id").GetString()));
        Assert.Same(repl.SessionCallIds, repl.Client.GetService<ResponsesClient>()!.SessionCallIds);
    }

    // ---- Stream failures ----

    [Theory]
    [InlineData("failed", "context_length_exceeded: Your input exceeds the context window of this model.")]
    [InlineData("truncated", "without a terminal event")]
    public async Task StreamFailure_FailsTheTurn_WithoutARetry_AndCommitsNoAssistantMessage(string fixture, string expected)
    {
        var handler = ResponsesHandler.Streams(Stream(fixture));
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "go\n/exit\n", stderr: stderr);

        await repl.RunAsync();

        Assert.Single(handler.Requests);
        Assert.Contains("Error: ", stderr.ToString());
        Assert.Contains(expected, stderr.ToString());
        Assert.DoesNotContain(repl.Session.Transcript, m => m.Role == ChatRole.Assistant);
        var line = Assert.Single(ProviderLines(repl.Session.SessionId));
        Assert.Equal("error", line.GetProperty("outcome").GetString());
    }

    // ---- Sign-in ----

    [Fact]
    public async Task NoSignIn_FailsTheTurnWithTheSignInsMessage_AndSendsNoRequest()
    {
        var handler = new ResponsesHandler();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "go\n/exit\n", stderr: stderr, signIn: SignIn(signedIn: false));

        await repl.RunAsync();

        Assert.Empty(handler.Requests);
        Assert.Contains("Error: not signed in to ChatGPT; run codeninja login chatgpt", stderr.ToString());
        Assert.False(File.Exists(AuthFile));
    }

    [Fact]
    public async Task Unauthorized_FailsTheTurn_WithTheLoginHint_AndNeverPrintsTheToken()
    {
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(401, "{\"detail\":\"token " + AccessToken + " was revoked\"}"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "go\n/exit\n", stdout, stderr);

        await repl.RunAsync();

        Assert.Single(handler.Requests);
        string error = Assert.Single(stderr.ToString().Split('\n'), l => l.Contains("HTTP 401", StringComparison.Ordinal)).TrimEnd();
        Assert.EndsWith("; run codeninja login chatgpt", error);
        Assert.DoesNotContain(AccessToken, stdout.ToString() + stderr);
        Assert.DoesNotContain(AccessToken, File.ReadAllText(Path.Combine(Sessions, repl.Session.SessionId + ".log.jsonl")));
    }

    [Fact]
    public async Task ApiKeyProfile_SignsWithItsKey_AndNeedsNoSignIn()
    {
        var handler = ResponsesHandler.Streams(Stream("answer"));
        var settings = CreateSettings();
        await using var repl = await Repl.CreateAsync(Project, settings, settings.Profiles!["other-provider"],
            new ConsoleTerminal(new StringReader("go\n/exit\n"), new StringWriter(), new StringWriter()),
            new ReplOptions { SessionFolder = Sessions, ProfileName = "other-provider",
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, handler),
            UserHomeOverride = Home, XdgConfigHomeOverride = Xdg });

        Assert.Equal(0, await repl.RunAsync());

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.example.com/v1/responses", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer sk-fixture-key", request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey("ChatGPT-Account-ID"));
        Assert.Equal("a.txt says alpha.", repl.Session.Transcript[^1].Text);
    }

    // Story 14.3: the built-in profile itself, through the real Responses client.
    [Fact]
    public async Task BuiltInChatGptProfile_SendsItsEndpointModelEffortAndTheOpenAiPrompt_SignedWithTheSignIn()
    {
        const string name = BuiltInProfiles.ChatGptGpt61Sol;
        var settings = new Settings(
            DefaultProfile: name,
            Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase) { [name] = BuiltInProfiles.GetBuiltInProfiles()[name] },
            Jev: new JevSettings(ApiKey: ""));
        var handler = ResponsesHandler.Streams(Stream("answer"));
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "go\n/exit\n", stderr: stderr, profile: name, settings: settings);

        Assert.Equal(0, await repl.RunAsync());

        Assert.DoesNotContain("Error", stderr.ToString());
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://chatgpt.com/backend-api/codex/responses", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer " + AccessToken, request.Headers["Authorization"]);
        Assert.Equal("acct-own", request.Headers["ChatGPT-Account-ID"]);

        var body = request.Json();
        Assert.Equal("gpt-6.1-sol", body.GetProperty("model").GetString());
        Assert.Equal("high", body.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(body.TryGetProperty("temperature", out _));
        Assert.False(body.TryGetProperty("top_p", out _));
        Assert.StartsWith(CodeNinja.Prompts.PromptVariants.GetVariant("openai").Trim() + "\n\n", body.GetProperty("instructions").GetString());
        Assert.Equal("a.txt says alpha.", repl.Session.Transcript[^1].Text);
    }

    // ---- Client selection ----

    [Theory]
    [InlineData("responses", "responses")]
    [InlineData("Responses", "responses")]
    [InlineData("RESPONSES", "responses")]
    [InlineData("chat-completions", "chat-completions")]
    [InlineData("", "chat-completions")]
    [InlineData("anthropic", "anthropic")]
    [InlineData("responses ", "chat-completions")]
    [InlineData("anthropic-messages", "chat-completions")]
    public void CreateDefaultClient_PicksTheClientByProtocol_AndUnknownValuesStayOnChatCompletions(string protocol, string expected)
    {
        var profile = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com/v1", "k"), Protocol: protocol);
        var ids = new HashSet<string>(StringComparer.Ordinal);

        using var client = Repl.CreateDefaultClient(profile, ids, new ResponsesHandler());

        switch (expected)
        {
            case "responses":
                var responses = Assert.IsType<ResponsesClient>(client);
                Assert.Same(ids, responses.SessionCallIds);
                Assert.Equal("https://p.example.com/v1/responses", responses.RequestUri.AbsoluteUri);
                break;
            case "anthropic":
                var anthropic = Assert.IsType<AnthropicMessagesClient>(client);
                Assert.Same(ids, anthropic.SessionCallIds);
                Assert.Equal("https://p.example.com/v1/v1/messages", anthropic.RequestUri.AbsoluteUri);
                break;
            default:
                Assert.Same(ids, Assert.IsType<ChatCompletionsClient>(client).SessionCallIds);
                break;
        }
    }

    // ---- Secrets ----

    [Fact]
    public async Task SecretScan_NoTokenInTheSessionFolder_TheTerminalOutput_OrAJevRequest()
    {
        // The Codex CLI has a sign-in too; CodeNinja's own wins, and neither may leak.
        _secrets.WriteCodex(CodexHome, FakeClock.Start.AddHours(1));
        var signIn = SignIn();

        // Every Read is asked about, so the ask brake sends Jev the call and its input.
        var jev = new RecordingJevClient((_, questions, _) =>
        {
            var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal);
            if (questions.Any(q => q.Id == AskBrakePoint.RiskyQuestionId)) answers["risky"] = new JevAnswer("noul", Noul: 0.05);
            using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers));
            return Task.FromResult(new JevResult("jev-1.13.0", answers, raw.RootElement.Clone()));
        });
        var settings = CreateSettings(
            jev: new JevSettings(ApiKey: "", Enabled: true),
            hooks: new HookSettings(PreToolUse: [new(Matcher: "Read", Hooks: [new(Command: "gate")])]));

        // A full tool loop, then a turn the endpoint rejects with a body that echoes the token back.
        var handler = ResponsesHandler.Streams(ToolLoop());
        handler.Enqueue(() => ResponsesHandler.Status(401, "{\"detail\":\"token " + AccessToken + " was revoked\"}"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        string sessionId;
        await using (var repl = await CreateReplAsync(handler, "read both files\nand again\n/exit\n", stdout, stderr, settings: settings, signIn: signIn,
                   jev: jev, hooks: new RecordingHooks(() => { }, AskOutput)))
        {
            await repl.RunAsync();
            sessionId = repl.Session.SessionId;
        }

        // The run did use the sign-in, did reach Jev and did write its session files.
        Assert.Equal(4, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("Bearer " + AccessToken, r.Headers["Authorization"]));
        Assert.Contains(jev.Requests, r => r.Questions.Any(q => q.Id == AskBrakePoint.RiskyQuestionId));
        Assert.Contains("HTTP 401", stderr.ToString());
        var files = Directory.GetFiles(Sessions, "*", SearchOption.AllDirectories);
        Assert.Contains(files, f => Path.GetFileName(f) == sessionId + ".jsonl");
        Assert.Contains(files, f => Path.GetFileName(f) == sessionId + ".log.jsonl");

        var secrets = _secrets.All.ToList();
        Assert.Equal(6, secrets.Count);
        Assert.Contains(AccessToken, secrets);
        string jevText = string.Join("\n", jev.Requests.Select(r => r.State + "\n" + JsonSerializer.Serialize(r.Questions)));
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

/// <summary>
/// The REPL's own default factory with the default sign-in (<see cref="ChatGptSignIn.CreateDefault"/>), which reads the
/// environment's state and Codex folders; both are pointed at a temp folder, so the developer's are never read. No
/// usable sign-in exists there, so no request is ever sent.
/// </summary>
[Collection("SequentialCli")]
public sealed class ReplResponsesDefaultSignInTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-responses-default-").FullName;
    private readonly string? _originalStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
    private readonly string? _originalCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");

    public ReplResponsesDefaultSignInTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "project"));
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(_root, "state"));
        Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(_root, "codex"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", _originalStateHome);
        Environment.SetEnvironmentVariable("CODEX_HOME", _originalCodexHome);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task DefaultFactory_SharesOneSignInBetweenItsClientsAndTheProfileCheck_AndWarnsOnTheTerminalsErrorOutput()
    {
        // A corrupt credentials file is a warning plus "not signed in"; one sign-in instance warns about it once,
        // whether a client's request or the /profile check (Story 14.3) reads it.
        string authFile = AuthPaths.CodeNinjaAuthFile();
        Assert.StartsWith(_root, authFile);
        Directory.CreateDirectory(Path.GetDirectoryName(authFile)!);
        File.WriteAllText(authFile, "{ not json");

        var profile = new Profile(ModelId: "gpt-fixture", Provider: new ProviderSettings(Auth: ProviderSettings.ChatGptAuth),
            Protocol: "responses", PromptVariant: "glm");
        var settings = new Settings(
            DefaultProfile: "sub",
            Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
            {
                ["sub"] = profile,
                ["sub2"] = profile with { ModelId = "gpt-other" }
            },
            Jev: new JevSettings(ApiKey: ""));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await Repl.CreateAsync(Path.Combine(_root, "project"), settings, profile,
            new ConsoleTerminal(new StringReader("go\n/profile sub2\ngo again\n/exit\n"), stdout, stderr),
            new ReplOptions { SessionFolder = Path.Combine(_root, "sessions"), ProfileName = "sub",
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "xdg") });

        Assert.IsType<ResponsesClient>(repl.Client.GetService<ResponsesClient>());
        await repl.RunAsync();

        // Story 14.3: without a sign-in the switch is refused and the session stays on its profile.
        Assert.DoesNotContain("Switched to profile", stdout.ToString());
        Assert.Contains("Cannot switch to profile 'sub2': not signed in to ChatGPT; run codeninja login chatgpt", stderr.ToString());
        string[] errors = stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, errors.Count(l => l.Contains("Error: not signed in to ChatGPT; run codeninja login chatgpt", StringComparison.Ordinal)));
        Assert.Single(errors, l => l.Contains("warning:", StringComparison.Ordinal) && l.Contains(authFile, StringComparison.Ordinal));
        Assert.Equal("{ not json", File.ReadAllText(authFile));
    }
}
