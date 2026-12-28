using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Prompts;
using CodeNinja.Providers;
using CodeNinja.Tests.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The Anthropic Messages client through the REPL: <see cref="Repl.CreateDefaultClient"/> over recorded streams, with
/// a profile that names its endpoint, so <c>ANTHROPIC_BASE_URL</c> is never read. No request leaves the process.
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

    private static Settings CreateSettings() => new(
        DefaultProfile: "claude",
        Profiles: [
            new("claude", Model: "claude-fixture", Endpoint: Endpoint, ApiKey: ApiKey,
                Protocol: "anthropic", Effort: "high", PromptVariant: "claude")
        ],
        Tools: new ToolSettings(MaxIterations: 6),
        Jev: new JevSettings(ApiKey: ""));

    private async Task<Repl> CreateReplAsync(ResponsesHandler handler, string input, StringWriter stdout, StringWriter stderr)
    {
        var settings = CreateSettings();
        return await TestRepl.CreateAsync(Project, settings, settings.ProfileNamed("claude"),
            new ConsoleTerminal(new StringReader(input), stdout, stderr),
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
        await using (var repl = await CreateReplAsync(handler, "read a.txt\nand now?\n/exit\n", stdout, stderr))
        {
            Assert.Equal(0, await repl.RunAsync());
        }

        Assert.DoesNotContain("Error", stderr.ToString());
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("https://gw.example.com/v1/messages", request.Uri.AbsoluteUri);
            Assert.Equal(ApiKey, request.Headers["x-api-key"]);
            Assert.False(request.Headers.ContainsKey("Authorization"));

            var body = request.Json();
            Assert.Equal("claude-fixture", body.GetProperty("model").GetString());
            Assert.Equal("""{"type":"ephemeral"}""", body.GetProperty("cache_control").GetRawText());
            Assert.Equal("""{"type":"adaptive","display":"summarized"}""", body.GetProperty("thinking").GetRawText());
            Assert.Equal("""{"effort":"high"}""", body.GetProperty("output_config").GetRawText());
            Assert.False(body.TryGetProperty("tool_choice", out _));
            Assert.Contains(body.GetProperty("tools").EnumerateArray(), t =>
                t.GetProperty("name").GetString() == "Read" && t.GetProperty("input_schema").GetProperty("type").GetString() == "object");
            // The Claude prompt travels as system, never as a message.
            string prompt = PromptLibrary.BuiltIn.Resolve("claude").Text.Trim()
                .Replace("`Bash`", OperatingSystem.IsWindows() ? "`PowerShell`" : "`Bash`", StringComparison.Ordinal);
            Assert.StartsWith(prompt + "\n\n", body.GetProperty("system").GetString());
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
        // The recorded SSE fixture uses forward slashes even on Windows; replay the exact argument.
        Assert.Equal(Project.Replace('\\', '/') + "/a.txt", toolUse.GetProperty("input").GetProperty("file_path").GetString());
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

        // The session file keeps every thinking block with the client's origin, also the ones no longer sent.
        string session = SessionFiles.Single(Sessions);
        var assistants = SessionFiles.Transcript(session).Where(m => m.Role == ChatRole.Assistant).ToList();
        Assert.Equal(3, assistants.Count);
        Assert.All(assistants, m => Assert.Equal(Origin("claude-fixture"), m.AdditionalProperties!["cn.origin"]?.ToString()));
        Assert.All(assistants.Take(2), m => Assert.False(string.IsNullOrEmpty(m.Contents.OfType<TextReasoningContent>().Single().ProtectedData)));
        Assert.Empty(assistants[2].Contents.OfType<TextReasoningContent>());

        // One provider line per request, with the token counts each stream reported.
        var lines = ProviderLines(SessionFiles.IdOf(session));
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
    public async Task ToolLoop_TextBeforeAndAfterTheThinkingAndTheCall_GoesBackInTheOrderItArrived_WithTheThinkingUnchanged()
    {
        const string thinking = """{"type":"thinking","thinking":"Read it first.","signature":"sig-order-1"}""";
        string path = JsonSerializer.Serialize(Path.Combine(Project, "a.txt"), TestJson.Options);
        string first = AnthropicFixtures.Events(
            AnthropicFixtures.Start,
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Let me look. "}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
            """{"type":"content_block_delta","index":1,"delta":{"type":"thinking_delta","thinking":"Read it first."}}""",
            """{"type":"content_block_delta","index":1,"delta":{"type":"signature_delta","signature":"sig-order-1"}}""",
            """{"type":"content_block_stop","index":1}""",
            $$$$"""{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_order_a","name":"Read","input":{"file_path":{{{{path}}}}}}}""",
            """{"type":"content_block_stop","index":2}""",
            """{"type":"content_block_start","index":3,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":3,"delta":{"type":"text_delta","text":"Reading a.txt now."}}""",
            """{"type":"content_block_stop","index":3}""",
            AnthropicFixtures.MessageDelta("tool_use"),
            AnthropicFixtures.Stop);
        var handler = ResponsesHandler.Streams(first, Stream("answer"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        await using var repl = await CreateReplAsync(handler, "read a.txt\n/exit\n", stdout, stderr);

        Assert.Equal(0, await repl.RunAsync());

        Assert.DoesNotContain("Error", stderr.ToString());
        Assert.Equal(2, handler.Requests.Count);
        var second = handler.Requests[1];
        Assert.Equal(["user:text", "assistant:text,thinking,tool_use,text", "user:tool_result"], second.Shape());
        var content = second.Messages()[1].GetProperty("content");
        Assert.Equal("Let me look. ", content[0].GetProperty("text").GetString());
        Assert.Equal(thinking, content[1].GetRawText());
        Assert.Equal("toolu_order_a", content[2].GetProperty("id").GetString());
        Assert.Equal(Path.Combine(Project, "a.txt"), content[2].GetProperty("input").GetProperty("file_path").GetString());
        Assert.Equal("Reading a.txt now.", content[3].GetProperty("text").GetString());
        Assert.Contains("alpha", Assert.Single(second.Blocks("tool_result")).GetProperty("content").GetString());
    }
}

/// <summary>
/// The start with only <c>ANTHROPIC_API_KEY</c> set and no profile chosen: it falls back to <c>Claude Haiku 5.5</c> on the
/// Anthropic client, whose requests go to <c>ANTHROPIC_BASE_URL</c> when it is set, else <c>https://api.anthropic.com</c>.
/// The variables are process-wide, so this runs in the <c>SequentialCli</c> collection and puts every one it touches
/// back. The provider is a scripted handler: no request leaves the process.
/// </summary>
[Collection("SequentialCli")]
public sealed class ReplAnthropicDefaultProviderTests : IDisposable
{
    private const string Key = "sk-ant-fixture-key-0123456789";

    private static readonly string[] Variables =
    [
        "ANTHROPIC_BASE_URL", "ANTHROPIC_API_KEY", "ZHIPU_API_KEY", "DEEPSEEK_API_KEY", "MOONSHOT_API_KEY",
        "MISTRAL_API_KEY", "FIREWORKS_API_KEY", "CODENINJA_PROJECT_ROOT"
    ];

    private readonly string _root = Directory.CreateTempSubdirectory("cn-repl-anthropic-default-").FullName;
    private readonly Dictionary<string, string?> _original = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    private string Project => Path.Combine(_root, "project");
    private string UserRoot => Path.Combine(_root, "user");

    public ReplAnthropicDefaultProviderTests()
    {
        Directory.CreateDirectory(Project);
        foreach (string variable in Variables) Environment.SetEnvironmentVariable(variable, null);
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", Key);
        Environment.SetEnvironmentVariable("CODENINJA_PROJECT_ROOT", Project);
    }

    public void Dispose()
    {
        foreach (var (variable, value) in _original) Environment.SetEnvironmentVariable(variable, value);
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(null, "https://api.anthropic.com/v1/messages", null)]
    [InlineData("http://127.0.0.1:9/gw/", "http://127.0.0.1:9/gw/v1/messages", "http://127.0.0.1:9/gw")]
    public async Task NoProfileChosen_OnlyTheAnthropicKeySet_RunsClaudeHaikuOnTheAnthropicClient_AtTheBaseUrlOrTheAnthropicApi(
        string? baseUrl, string expected, string? hashed)
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", baseUrl);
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
        Assert.Equal(expected, request.Uri.AbsoluteUri);
        Assert.Equal(Key, request.Headers["x-api-key"]);
        Assert.Equal("claude-haiku-5-5", request.Json().GetProperty("model").GetString());

        // This project's one session records the fallback profile, the note and the endpoint's origin.
        string folder = SessionPaths.GetSessionFolder(Project, Path.Combine(UserRoot, "state"));
        string session = SessionFiles.Single(folder);
        Assert.Equal("Claude Haiku 5.5", SessionFiles.Lines(session)[0].GetProperty("profile").GetString());
        string origin = hashed is null
            ? "anthropic|claude-haiku-5-5|anthropic"
            : "custom:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hashed))) + "|claude-haiku-5-5|anthropic";
        Assert.Equal(origin, SessionFiles.Transcript(session)[^1].AdditionalProperties!["cn.origin"]?.ToString());
        var notes = File.ReadLines(Path.Combine(folder, SessionFiles.IdOf(session) + ".log.jsonl"))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .Where(e => e.GetProperty("kind").GetString() == "startup-note")
            .Select(e => e.GetProperty("message").GetString())
            .ToList();
        Assert.Contains("'Claude Haiku 5.5'", Assert.Single(notes));
    }
}
