using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Tests.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The Anthropic Messages client through the REPL: <see cref="Repl.CreateDefaultClient"/> over recorded streams, with
/// profiles that name their endpoint, so <c>ANTHROPIC_BASE_URL</c> is never read. No request leaves the process.
/// </summary>
public sealed class ReplAnthropicTests : IDisposable
{
    private const string Endpoint = "https://gw.example.com";
    private const string ApiKey = "sk-ant-fixture-key-0123456789";

    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-anthropic-").FullName;

    private string Project => Path.Combine(_root, "project");
    private string Sessions => Path.Combine(_root, "sessions");
    private string Home => Path.Combine(_root, "home");
    private string Xdg => Path.Combine(_root, "xdg");

    public ReplAnthropicTests()
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "a.txt"), "alpha\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Profile Claude(string model) => new(ModelId: model, Provider: new ProviderSettings(Endpoint, ApiKey),
        Protocol: "anthropic", ReasoningEffort: "high", PromptVariant: "claude");

    private static Settings CreateSettings() => new(
        DefaultProfile: "claude",
        Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"] = Claude("claude-fixture"),
            ["claude-other"] = Claude("claude-other")
        },
        Tools: new ToolSettings(MaxIterations: 6),
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(ResponsesHandler handler, string input, StringWriter? stdout = null, StringWriter? stderr = null)
    {
        var settings = CreateSettings();
        return await Repl.CreateAsync(Project, settings, settings.Profiles!["claude"],
            new ConsoleTerminal(new StringReader(input), stdout ?? new StringWriter(), stderr ?? new StringWriter()),
            new ReplOptions { SessionFolder = Sessions, ProfileName = "claude",
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, handler),
            UserHomeOverride = Home, XdgConfigHomeOverride = Xdg });
    }

    private string Stream(string name) => AnthropicFixtures.Read(name, Project);

    private static string Origin(string model) =>
        "custom:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Endpoint))) + "|" + model + "|anthropic";

    private List<JsonElement> ProviderLines(string sessionId) =>
        File.ReadLines(Path.Combine(Sessions, sessionId + ".log.jsonl"))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(e => e.GetProperty("kind").GetString() == "provider")
            .ToList();

    [Fact]
    public async Task ToolLoop_SendsTheThinkingBackWithinTheTurn_AndTheNextTurnDropsIt_KeepingTextCallsAndResults()
    {
        var handler = ResponsesHandler.Streams(Stream("tool-loop-1"), Stream("tool-loop-2"), Stream("answer"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "read a.txt\nand now?\n/exit\n", stdout, stderr);

        Assert.Equal(0, await repl.RunAsync());

        Assert.DoesNotContain("Error", stderr.ToString());
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("https://gw.example.com/v1/messages", request.Uri.AbsoluteUri);
            Assert.Equal(ApiKey, request.Headers["x-api-key"]);
            Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));

            var body = request.Json();
            Assert.Equal("claude-fixture", body.GetProperty("model").GetString());
            Assert.Equal(32000, body.GetProperty("max_tokens").GetInt32());
            Assert.Equal("""{"type":"ephemeral"}""", body.GetProperty("cache_control").GetRawText());
            Assert.Equal("""{"type":"adaptive","display":"summarized"}""", body.GetProperty("thinking").GetRawText());
            Assert.Equal("""{"effort":"high"}""", body.GetProperty("output_config").GetRawText());
            Assert.False(body.TryGetProperty("tool_choice", out _));
            Assert.StartsWith(CodeNinja.Prompts.PromptVariants.GetVariant("claude").Trim() + "\n\n", body.GetProperty("system").GetString());
            Assert.Contains(body.GetProperty("tools").EnumerateArray(), t =>
                t.GetProperty("name").GetString() == "Read" && t.GetProperty("input_schema").GetProperty("type").GetString() == "object");
            // The system prompt travels as system, never as a message.
            Assert.All(request.Messages(), m => Assert.Contains(m.GetProperty("role").GetString(), new[] { "user", "assistant" }));
        });

        // Request 1: only the user's message.
        Assert.Equal(["user:text"], handler.Requests[0].Shape());

        // Request 2, same turn: step 1's thinking block (with its signature) first, then its call, then the result.
        var second = handler.Requests[1];
        Assert.Equal(["user:text", "assistant:thinking,tool_use", "user:tool_result"], second.Shape());
        var thinking = Assert.Single(second.Blocks("thinking"));
        Assert.True(JsonElement.DeepEquals(Assert.Single(AnthropicFixtures.ThinkingBlocks(Stream("tool-loop-1"))), thinking));
        Assert.Equal("EqQBCkYIBxgCKkB-fixture-signature-loop-1", thinking.GetProperty("signature").GetString());
        var toolUse = Assert.Single(second.Blocks("tool_use"));
        Assert.Equal("toolu_fixture_read_a", toolUse.GetProperty("id").GetString());
        Assert.Equal("Read", toolUse.GetProperty("name").GetString());
        Assert.Equal(Path.Combine(Project, "a.txt"), toolUse.GetProperty("input").GetProperty("file_path").GetString());
        var result = Assert.Single(second.Blocks("tool_result"));
        Assert.Equal("toolu_fixture_read_a", result.GetProperty("tool_use_id").GetString());
        Assert.Contains("alpha", result.GetProperty("content").GetString());

        // Request 3, next turn: the earlier turn's thinking is gone; its call, result and answer are not.
        var third = handler.Requests[2];
        Assert.Equal(["user:text", "assistant:tool_use", "user:tool_result", "assistant:text", "user:text"], third.Shape());
        Assert.Empty(third.Blocks("thinking"));
        Assert.DoesNotContain("signature", third.Body);
        Assert.Equal("toolu_fixture_read_a", Assert.Single(third.Blocks("tool_use")).GetProperty("id").GetString());
        Assert.Equal("a.txt says alpha.", third.Messages()[3].GetProperty("content")[0].GetProperty("text").GetString());
        Assert.EndsWith("and now?", third.Messages()[4].GetProperty("content")[0].GetProperty("text").GetString());

        // The thinking text travels only inside its raw block, never on its own, and only within its turn.
        Assert.Equal(1, second.Body.Split("The user wants a.txt.").Length - 1);
        Assert.DoesNotContain("The user wants a.txt.", third.Body);

        // The transcript keeps every thinking block with the client's origin, also the ones no longer sent.
        var assistants = repl.Session.Transcript.Where(m => m.Role == ChatRole.Assistant).ToList();
        Assert.Equal(3, assistants.Count);
        Assert.All(assistants, m => Assert.Equal(Origin("claude-fixture"), m.AdditionalProperties!["cn.origin"]?.ToString()));
        Assert.All(assistants.Take(2), m => Assert.False(string.IsNullOrEmpty(m.Contents.OfType<TextReasoningContent>().Single().ProtectedData)));
        Assert.Empty(assistants[2].Contents.OfType<TextReasoningContent>());

        // One provider line per request, with the token counts each stream reported.
        var lines = ProviderLines(repl.Session.SessionId);
        Assert.Equal(3, lines.Count);
        Assert.Equal(["tool_calls", "stop", "stop"], lines.Select(l => l.GetProperty("finishReason").GetString()));
        Assert.Equal([1200L, 1300L, 1320L], lines.Select(l => l.GetProperty("inputTokens").GetInt64()));
        Assert.Equal([0L, 1220L, 1300L], lines.Select(l => l.GetProperty("cachedInputTokens").GetInt64()));
        Assert.Equal([48L, 24L, 4L], lines.Select(l => l.GetProperty("outputTokens").GetInt64()));
        Assert.Equal([32L, 8L], lines.Take(2).Select(l => l.GetProperty("reasoningTokens").GetInt64()));

        // The terminal showed the thinking and both answers.
        string output = stdout.ToString();
        Assert.Contains("The user wants a.txt. ", output);
        Assert.Contains("I will read it.", output);
        Assert.Contains("a.txt says alpha.", output);
        Assert.Contains("Still alpha.", output);
    }

    [Fact]
    public async Task ProfileSwitch_ToAnotherOrigin_SendsNoThinking_AndTheSessionFileKeepsIt()
    {
        var handler = ResponsesHandler.Streams(Stream("tool-loop-1"), Stream("tool-loop-2"), Stream("answer"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "read a.txt\n/profile claude-other\nand now?\n/exit\n", stdout, stderr);

        Assert.Equal(0, await repl.RunAsync());

        Assert.DoesNotContain("Error", stderr.ToString());
        Assert.Contains("Switched to profile 'claude-other'", stdout.ToString());
        var request = handler.Requests[2];
        Assert.Equal("claude-other", request.Json().GetProperty("model").GetString());
        Assert.Equal(["user:text", "assistant:tool_use", "user:tool_result", "assistant:text", "user:text"], request.Shape());
        Assert.Empty(request.Blocks("thinking"));
        Assert.DoesNotContain("signature", request.Body);
        Assert.Equal(Origin("claude-other"), repl.Session.Transcript[^1].AdditionalProperties!["cn.origin"]?.ToString());

        string path = repl.SessionFilePath;
        await repl.DisposeAsync();
        Assert.Contains("EqQBCkYIBxgCKkB-fixture-signature-loop-1", File.ReadAllText(path));
    }

    [Fact]
    public async Task PromptTooLong_FailsTheTurn_WithTheHandoffOffer_AndCommitsNoAssistantMessage()
    {
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(400,
            """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 1000123 tokens > 1000000 maximum"}}"""));
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "go\n/exit\n", stderr: stderr);

        await repl.RunAsync();

        Assert.Single(handler.Requests);
        Assert.Contains("prompt is too long: 1000123 tokens > 1000000 maximum", stderr.ToString());
        Assert.Contains(Repl.ContextTooLongOffer, stderr.ToString());
        Assert.DoesNotContain(repl.Session.Transcript, m => m.Role == ChatRole.Assistant);
        Assert.DoesNotContain(ApiKey, stderr.ToString());
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("Anthropic")]
    [InlineData("ANTHROPIC")]
    public void CreateDefaultClient_PicksTheAnthropicClient_ForAnthropicInAnyCase(string protocol)
    {
        var profile = new Profile(ModelId: "m", Provider: new ProviderSettings("https://p.example.com", "k"), Protocol: protocol);
        var ids = new HashSet<string>(StringComparer.Ordinal);

        using var client = Repl.CreateDefaultClient(profile, ids, new ResponsesHandler());

        var typed = Assert.IsType<AnthropicMessagesClient>(client);
        Assert.Same(ids, typed.SessionCallIds);
        Assert.Equal("https://p.example.com/v1/messages", typed.RequestUri.AbsoluteUri);
    }
}

/// <summary>
/// The default Anthropic provider of a profile with no endpoint, and the built-in Claude profiles: requests go to
/// <c>ANTHROPIC_BASE_URL</c> when it is set, else <c>https://api.anthropic.com</c>, and a start with only
/// <c>ANTHROPIC_API_KEY</c> falls back to <c>Claude Opus 5.5</c>. The variables are process-wide, so this runs in the
/// <c>SequentialCli</c> collection and puts every one it touches back. The provider is a scripted handler: no request
/// leaves the process.
/// </summary>
[Collection("SequentialCli")]
public sealed class ReplAnthropicDefaultProviderTests : IDisposable
{
    private const string Key = "sk-ant-fixture-key-0123456789";

    private static readonly string[] Variables =
    [
        "ANTHROPIC_BASE_URL", "ANTHROPIC_API_KEY", "ZHIPU_API_KEY", "DEEPSEEK_API_KEY", "MOONSHOT_API_KEY",
        "DASHSCOPE_API_KEY", "FIREWORKS_API_KEY", "CODENINJA_PROJECT_ROOT"
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-anthropic-default-").FullName;
    private readonly Dictionary<string, string?> _original = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");

    public ReplAnthropicDefaultProviderTests()
    {
        Directory.CreateDirectory(Project);
        File.WriteAllText(Path.Combine(Project, "a.txt"), "alpha\n");
        foreach (string variable in Variables) Environment.SetEnvironmentVariable(variable, null);
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", Key);
    }

    public void Dispose()
    {
        foreach (var (variable, value) in _original) Environment.SetEnvironmentVariable(variable, value);
        Directory.Delete(_root, recursive: true);
    }

    private static Profile BuiltIn(string name) => ProfileResolver.ResolveProfile(BuiltInProfiles.GetDefaultSettings(), name);

    /// <summary>Runs one prompt on <paramref name="name"/> through the REPL and returns the one request it sent.</summary>
    private async Task<(ResponsesRequest Request, Repl Repl)> RunBuiltInAsync(string name)
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer", Project));
        var settings = new Settings(
            DefaultProfile: name,
            Profiles: new Dictionary<string, Profile>(StringComparer.OrdinalIgnoreCase) { [name] = BuiltInProfiles.GetBuiltInProfiles()[name] },
            Jev: new JevSettings(ApiKey: ""));
        var stderr = new StringWriter();
        var repl = await Repl.CreateAsync(Project, settings, BuiltIn(name),
            new ConsoleTerminal(new StringReader("go\n/exit\n"), new StringWriter(), stderr),
            new ReplOptions { SessionFolder = Path.Combine(_root, "sessions"), ProfileName = name,
            SessionClientFactory = (p, ids) => Repl.CreateDefaultClient(p, ids, handler),
            UserHomeOverride = Path.Combine(_root, "home"), XdgConfigHomeOverride = Path.Combine(_root, "xdg") });

        Assert.Equal(0, await repl.RunAsync());
        Assert.DoesNotContain("Error", stderr.ToString());
        Assert.Equal("Still alpha.", repl.Session.Transcript[^1].Text);
        return (Assert.Single(handler.Requests), repl);
    }

    [Theory]
    [InlineData(BuiltInProfiles.ClaudeOpus55, "claude-opus-5-5")]
    [InlineData(BuiltInProfiles.ClaudeFable51, "claude-fable-5-1")]
    [InlineData(BuiltInProfiles.ClaudeSonnet55, "claude-sonnet-5-5")]
    [InlineData(BuiltInProfiles.ClaudeHaiku55, "claude-haiku-5-5")]
    public async Task BuiltInClaudeProfile_BaseUrlUnset_PostsToApiAnthropicCom_WithItsModelEffortAndTheClaudePrompt(string name, string model)
    {
        var (request, repl) = await RunBuiltInAsync(name);
        await using (repl)
        {
            Assert.Equal("https://api.anthropic.com/v1/messages", request.Uri.AbsoluteUri);
            Assert.Equal(Key, request.Headers["x-api-key"]);
            Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);

            var body = request.Json();
            Assert.Equal(model, body.GetProperty("model").GetString());
            Assert.Equal("high", body.GetProperty("output_config").GetProperty("effort").GetString());
            Assert.False(body.TryGetProperty("temperature", out _));
            Assert.False(body.TryGetProperty("top_p", out _));
            Assert.False(body.TryGetProperty("top_k", out _));
            Assert.StartsWith(CodeNinja.Prompts.PromptVariants.GetVariant("claude").Trim() + "\n\n", body.GetProperty("system").GetString());

            string origin = $"anthropic|{model}|anthropic";
            Assert.Equal(origin, repl.Session.Transcript[^1].AdditionalProperties!["cn.origin"]?.ToString());
            Assert.Equal(origin, ChatCompletionsClient.OriginFor(BuiltIn(name)));
        }
    }

    [Theory]
    [InlineData("http://127.0.0.1:9/gw/", "http://127.0.0.1:9/gw/v1/messages", "http://127.0.0.1:9/gw")]
    [InlineData("  https://proxy.example.com  ", "https://proxy.example.com/v1/messages", "https://proxy.example.com")]
    [InlineData("https://proxy.example.com/v1/messages", "https://proxy.example.com/v1/messages", "https://proxy.example.com/v1/messages")]
    public async Task BuiltInClaudeProfile_BaseUrlSet_PostsThere_AndTheOriginIsCustomByThatUrl(string baseUrl, string expected, string hashed)
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", baseUrl);

        var (request, repl) = await RunBuiltInAsync(BuiltInProfiles.ClaudeHaiku55);
        await using (repl)
        {
            Assert.Equal(expected, request.Uri.AbsoluteUri);
            Assert.Equal(Key, request.Headers["x-api-key"]);
            Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);

            string origin = "custom:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hashed))) + "|claude-haiku-5-5|anthropic";
            Assert.Equal(origin, repl.Session.Transcript[^1].AdditionalProperties!["cn.origin"]?.ToString());
            Assert.Equal(origin, ChatCompletionsClient.OriginFor(BuiltIn(BuiltInProfiles.ClaudeHaiku55)));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void BlankEndpoint_BaseUrlUnsetOrBlank_IsTheAnthropicApi(string? baseUrl)
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", baseUrl);
        var profile = new Profile(ModelId: "m", Provider: new ProviderSettings(" ", "k"), Protocol: "anthropic");

        using var client = Assert.IsType<AnthropicMessagesClient>(Repl.CreateDefaultClient(profile, new HashSet<string>(), new ResponsesHandler()));

        Assert.Equal("https://api.anthropic.com/v1/messages", client.RequestUri.AbsoluteUri);
        Assert.Equal("anthropic|m|anthropic", client.Origin);
    }

    [Fact]
    public void ExplicitEndpoint_BaseUrlSet_KeepsTheEndpoint()
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", "http://127.0.0.1:9/gw/");
        var profile = new Profile(ModelId: "m", Provider: new ProviderSettings("https://gw.example.com", "k"), Protocol: "anthropic");

        using var client = Assert.IsType<AnthropicMessagesClient>(Repl.CreateDefaultClient(profile, new HashSet<string>(), new ResponsesHandler()));

        Assert.Equal("https://gw.example.com/v1/messages", client.RequestUri.AbsoluteUri);
        Assert.Equal(client.Origin, ChatCompletionsClient.OriginFor(profile));
        Assert.StartsWith("custom:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("https://gw.example.com"))) + "|", client.Origin);
    }

    [Theory]
    [InlineData("chat-completions")]
    [InlineData("responses")]
    public void OtherProtocol_BlankEndpoint_NeverReadsTheBaseUrl(string protocol)
    {
        var profile = new Profile(ModelId: "m", Provider: new ProviderSettings(null, "k"), Protocol: protocol);
        string before = ChatCompletionsClient.OriginFor(profile);

        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", "http://127.0.0.1:9/gw/");

        Assert.Equal(before, ChatCompletionsClient.OriginFor(profile));
        using var client = Repl.CreateDefaultClient(profile, new HashSet<string>(), new ResponsesHandler());
        Assert.DoesNotContain("127.0.0.1", client.GetService<ChatClientMetadata>()?.ProviderUri?.ToString() ?? string.Empty);
        if (client is ResponsesClient responses) Assert.Equal("https://api.openai.com/v1/responses", responses.RequestUri.AbsoluteUri);
    }

    [Fact]
    public void BuiltInClaudeProfile_KeyUnset_IsTheUnsetVariableError()
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);

        var ex = Assert.Throws<UnsetEnvironmentVariableException>(() => BuiltIn(BuiltInProfiles.ClaudeHaiku55));

        Assert.Equal("ANTHROPIC_API_KEY", ex.VariableName);
    }

    [Fact]
    public async Task ChosenClaudeProfile_KeyUnset_ExitsTwoWithTheUnsetVariableError_AndSendsNothing()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
        var handler = ResponsesHandler.Streams(AnthropicFixtures.TextStream("OK"));
        var clients = 0;

        var result = await ProgramHarness.RunAsync(["-p", "Reply with OK", "--profile", "claude-haiku-5-5"], clientFactory: profile =>
        {
            clients++;
            return Repl.CreateDefaultClient(profile, new HashSet<string>(StringComparer.Ordinal), handler);
        }, userRoot: UserRoot);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Environment variable 'ANTHROPIC_API_KEY' referenced in profile", result.Stderr);
        Assert.Equal(0, clients);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task NoProfileChosen_OnlyTheAnthropicKeySet_FallsBackToClaudeOpus_WithANote_AndRunsOnTheAnthropicClient()
    {
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
        var handler = ResponsesHandler.Streams(AnthropicFixtures.TextStream("OK"));
        var clients = new List<IChatClient>();

        var result = await ProgramHarness.RunAsync(["-p", "Reply with OK"], clientFactory: profile =>
        {
            var client = Repl.CreateDefaultClient(profile, new HashSet<string>(StringComparer.Ordinal), handler);
            clients.Add(client);
            return client;
        }, userRoot: UserRoot);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("OK", result.Stdout);
        Assert.DoesNotContain("note:", result.Stderr);
        Assert.IsType<AnthropicMessagesClient>(Assert.Single(clients));

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.anthropic.com/v1/messages", request.Uri.AbsoluteUri);
        Assert.Equal(Key, request.Headers["x-api-key"]);
        Assert.Equal("claude-opus-5-5", request.Json().GetProperty("model").GetString());

        // The note and the recorded profile, in this project's one session.
        string folder = SessionPaths.GetSessionFolder(Project, Path.Combine(UserRoot, "state"));
        string log = Assert.Single(Directory.GetFiles(folder, "*.log.jsonl"));
        var notes = File.ReadLines(log)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(e => e.GetProperty("kind").GetString() == "startup-note")
            .Select(e => e.GetProperty("message").GetString())
            .ToList();
        Assert.Equal(["note: no profile chosen and ZHIPU_API_KEY is not set for 'GLM-5.3'; using 'Claude Opus 5.5'"], notes);
        string session = Assert.Single(Directory.GetFiles(folder, "*.jsonl"), f => !f.EndsWith(".log.jsonl", StringComparison.Ordinal));
        using var header = JsonDocument.Parse(File.ReadLines(session).First());
        Assert.Equal("Claude Opus 5.5", header.RootElement.GetProperty("profile").GetString());
    }
}
