using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Providers;

/// <summary>
/// The Anthropic Messages protocol client against recorded streams (two of them live captures): what it sends, what
/// each stream event becomes, when it retries, how thinking blocks travel back, and that no key reaches an exception
/// message. Every profile here names its endpoint, so <c>ANTHROPIC_BASE_URL</c> is never read; the blank-endpoint rules
/// are covered in <c>ReplAnthropicDefaultProviderTests</c>.
/// </summary>
public sealed class AnthropicMessagesClientTests
{
    private const string ApiKey = "sk-ant-fixture-key-0123456789";
    private const string Endpoint = "https://gw.example.com";
    private const string OriginKey = "cn.origin";

    private static readonly ChatMessage[] Go = [new(ChatRole.User, "go")];

    private static Profile ClaudeProfile(string? endpoint = Endpoint, string? effort = "high",
        Dictionary<string, object?>? extras = null, SamplingSettings? sampling = null, string model = "claude-fixture",
        string protocol = "anthropic", string? apiKey = ApiKey) =>
        new(ModelId: model, Provider: new ProviderSettings(endpoint, apiKey), Protocol: protocol, ReasoningEffort: effort,
            Sampling: sampling, Extras: extras);

    private static AnthropicMessagesClient Client(ResponsesHandler handler, Profile? profile = null, int maxRetries = 3,
        TimeSpan? initialBackoff = null, ISet<string>? sessionCallIds = null) =>
        new(new HttpClient(handler), profile ?? ClaudeProfile(), maxRetries, initialBackoff ?? TimeSpan.Zero, sessionCallIds,
            disposeHttpClient: true);

    private static async Task<List<ChatResponseUpdate>> Collect(AnthropicMessagesClient client, IEnumerable<ChatMessage>? messages = null,
        ChatOptions? options = null)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(messages ?? Go, options)) updates.Add(update);
        return updates;
    }

    private static string Text(IEnumerable<ChatResponseUpdate> updates) =>
        string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>()).Select(t => t.Text));

    private static string ReasoningText(IEnumerable<ChatResponseUpdate> updates) =>
        string.Concat(updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Select(t => t.Text));

    private static string? ProtectedData(IEnumerable<ChatResponseUpdate> updates) =>
        updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Select(r => r.ProtectedData).SingleOrDefault(p => p != null);

    private static List<FunctionCallContent> Calls(IEnumerable<ChatResponseUpdate> updates) =>
        updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).ToList();

    private static UsageDetails Usage(IEnumerable<ChatResponseUpdate> updates) =>
        updates.SelectMany(u => u.Contents.OfType<UsageContent>()).Single().Details;

    private static IEnumerable<string> Keys(JsonElement element) => element.EnumerateObject().Select(p => p.Name);

    private static AIFunction ReadTool() => AIFunctionFactory.Create((string file_path) => "contents", "Read", "Reads a file");

    private static ChatMessage Assistant(string? origin, params AIContent[] contents) => new(ChatRole.Assistant, contents)
    {
        AdditionalProperties = origin is null ? null : new AdditionalPropertiesDictionary { [OriginKey] = origin }
    };

    private static void AssertJson(string expected, JsonElement actual)
    {
        using var doc = JsonDocument.Parse(expected);
        Assert.True(JsonElement.DeepEquals(doc.RootElement, actual), $"actual: {actual.GetRawText()}");
    }

    /// <summary>Every object in <paramref name="actual"/> has its fields in the order of <paramref name="expected"/>.</summary>
    private static void AssertSameFieldOrder(JsonElement expected, JsonElement actual)
    {
        if (expected.ValueKind == JsonValueKind.Object)
        {
            Assert.Equal(Keys(expected), Keys(actual));
            foreach (var property in expected.EnumerateObject()) AssertSameFieldOrder(property.Value, actual.GetProperty(property.Name));
        }
        else if (expected.ValueKind == JsonValueKind.Array)
        {
            foreach (var (e, a) in expected.EnumerateArray().Zip(actual.EnumerateArray())) AssertSameFieldOrder(e, a);
        }
    }

    /// <summary>The <c>custom:&lt;hash&gt;</c> origin provider of an endpoint that names no known provider.</summary>
    private static string CustomProvider(string endpoint) =>
        "custom:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));

    private static string LiveProtectedData() =>
        "[" + string.Join(",", AnthropicFixtures.ThinkingBlocks(AnthropicFixtures.Read("live-thinking-tool-use")).Select(b => b.GetRawText())) + "]";

    // ---- Request: URL, headers, body ----

    [Fact]
    public async Task Request_PostsToTheEndpointsV1Messages_WithKeyVersionAndAccept_AndTheMessagesBody()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, [new(ChatRole.System, "You are CodeNinja."), new(ChatRole.User, "read a.txt")],
            new ChatOptions { Tools = [ReadTool()] });

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://gw.example.com/v1/messages", request.Uri.AbsoluteUri);
        Assert.Equal(request.Uri, client.RequestUri);
        Assert.Equal(ApiKey, request.Headers["x-api-key"]);
        Assert.Equal("2023-06-01", request.Headers["anthropic-version"]);
        Assert.Equal("text/event-stream", request.Headers["Accept"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.DoesNotContain(request.Headers.Keys, k => k.StartsWith("anthropic-beta", StringComparison.OrdinalIgnoreCase));

        var body = request.Json();
        Assert.Equal(
            ["model", "max_tokens", "stream", "cache_control", "system", "messages", "tools", "thinking", "output_config"],
            Keys(body));
        Assert.Equal("claude-fixture", body.GetProperty("model").GetString());
        Assert.Equal(32000, body.GetProperty("max_tokens").GetInt32());
        Assert.True(body.GetProperty("stream").GetBoolean());
        AssertJson("""{"type":"ephemeral"}""", body.GetProperty("cache_control"));
        Assert.Equal("You are CodeNinja.", body.GetProperty("system").GetString());
        AssertJson("""{"type":"adaptive","display":"summarized"}""", body.GetProperty("thinking"));
        AssertJson("""{"effort":"high"}""", body.GetProperty("output_config"));

        var tool = Assert.Single(body.GetProperty("tools").EnumerateArray());
        Assert.Equal(["name", "description", "input_schema"], Keys(tool));
        Assert.Equal("Read", tool.GetProperty("name").GetString());
        Assert.Equal("Reads a file", tool.GetProperty("description").GetString());
        Assert.True(JsonElement.DeepEquals(ReadTool().JsonSchema, tool.GetProperty("input_schema")));

        var message = Assert.Single(body.GetProperty("messages").EnumerateArray());
        Assert.Equal("""{"role":"user","content":[{"type":"text","text":"read a.txt"}]}""", message.GetRawText());
    }

    // Found in the first live run: the API answers HTTP 400 "input_schema does not support oneOf, allOf, or anyOf at the
    // top level" for the Symbols tool.
    [Fact]
    public async Task Request_ToolSchema_LosesOnlyItsTopLevelOneOfAllOfAndAnyOf()
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"a":{"anyOf":[{"type":"string"},{"type":"null"}]},"b":{"type":"string"}},
             "oneOf":[{"required":["a"]},{"required":["b"]}],"allOf":[{"required":["a"]}],"anyOf":[{"required":["b"]}],
             "additionalProperties":false}
            """);
        var tool = AIFunctionFactory.CreateDeclaration("Pick", "Picks one.", schema.RootElement.Clone());
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, options: new ChatOptions { Tools = [new DeclarationOnly(tool)] });

        var sent = Assert.Single(handler.Requests[0].Json().GetProperty("tools").EnumerateArray()).GetProperty("input_schema");
        AssertJson("""
            {"type":"object","properties":{"a":{"anyOf":[{"type":"string"},{"type":"null"}]},"b":{"type":"string"}},
             "additionalProperties":false}
            """, sent);
        // The function itself keeps its whole schema.
        Assert.True(tool.JsonSchema.TryGetProperty("oneOf", out _));
    }

    /// <summary>An <see cref="AIFunction"/> over a declaration, so a test can send any schema.</summary>
    private sealed class DeclarationOnly(AIFunctionDeclaration declaration) : AIFunction
    {
        public override string Name => declaration.Name;
        public override string Description => declaration.Description;
        public override JsonElement JsonSchema => declaration.JsonSchema;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task Request_NoToolsSystemOrEffort_LeavesTheOptionalFieldsOut_AndToolChoiceGoesOnlyWithTools()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler, ClaudeProfile(effort: " "));

        await Collect(client, options: new ChatOptions { ToolMode = ChatToolMode.None });

        var body = handler.Requests[0].Json();
        Assert.Equal(["model", "max_tokens", "stream", "cache_control", "messages", "thinking"], Keys(body));
    }

    [Fact]
    public async Task Request_ProfileWithoutAKey_SendsNoKeyHeader()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler, ClaudeProfile(apiKey: null));

        await Collect(client);

        Assert.False(handler.Requests[0].Headers.ContainsKey("x-api-key"));
        Assert.False(handler.Requests[0].Headers.ContainsKey("Authorization"));
        Assert.Equal("2023-06-01", handler.Requests[0].Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Request_ProfileLevelKey_WinsOverTheProvidersKey()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler, ClaudeProfile(apiKey: "provider-key") with { ApiKey = "profile-key" });

        await Collect(client);

        Assert.Equal("profile-key", handler.Requests[0].Headers["x-api-key"]);
    }

    [Theory]
    [InlineData("https://gw.example.com", "https://gw.example.com/v1/messages")]
    [InlineData("https://gw.example.com/", "https://gw.example.com/v1/messages")]
    [InlineData(" https://gw.example.com/anthropic/ ", "https://gw.example.com/anthropic/v1/messages")]
    [InlineData("https://gw.example.com/v1/messages", "https://gw.example.com/v1/messages")]
    [InlineData("https://gw.example.com/V1/Messages/", "https://gw.example.com/V1/Messages")]
    [InlineData("https://api.anthropic.com", "https://api.anthropic.com/v1/messages")]
    public async Task Request_Url_IsTheEndpointPlusV1Messages_UnlessItAlreadyEndsSo(string endpoint, string expected)
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler, ClaudeProfile(endpoint));

        await Collect(client);

        Assert.Equal(expected, handler.Requests[0].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Request_SamplingAndOptions_SendTemperatureTopPTopKAndMaxTokens_OptionsWin()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"), AnthropicFixtures.Read("answer"));
        using var client = Client(handler, ClaudeProfile(sampling: new SamplingSettings(Temperature: 0.2, TopP: 0.9, TopK: 40)));

        await Collect(client);
        await Collect(client, options: new ChatOptions { Temperature = 0.7f, TopP = 0.5f, TopK = 5, MaxOutputTokens = 256 });

        var fromProfile = handler.Requests[0].Json();
        Assert.Equal(["model", "max_tokens", "stream", "cache_control", "messages", "thinking", "output_config", "temperature", "top_p", "top_k"],
            Keys(fromProfile));
        Assert.Equal(0.2, fromProfile.GetProperty("temperature").GetDouble());
        Assert.Equal(0.9, fromProfile.GetProperty("top_p").GetDouble());
        Assert.Equal(40, fromProfile.GetProperty("top_k").GetInt32());
        Assert.Equal(32000, fromProfile.GetProperty("max_tokens").GetInt32());

        var fromOptions = handler.Requests[1].Json();
        Assert.Equal(0.7, fromOptions.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(0.5, fromOptions.GetProperty("top_p").GetDouble(), 3);
        Assert.Equal(5, fromOptions.GetProperty("top_k").GetInt32());
        Assert.Equal(256, fromOptions.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task Request_HeaderExtras_AreAppliedLast_AndReplaceTheClientsOwnHeaders()
    {
        using var headers = JsonDocument.Parse("""{"x-from-object":"o"}""");
        var extras = new Dictionary<string, object?>
        {
            ["header:anthropic-version"] = "2099-01-01",
            ["header:anthropic-beta"] = "some-beta",
            ["x-trace"] = "t-1",
            ["headers"] = headers.RootElement.Clone()
        };
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler, ClaudeProfile(extras: extras));

        await Collect(client);

        var request = handler.Requests[0];
        Assert.Equal("2099-01-01", request.Headers["anthropic-version"]);
        Assert.Equal("some-beta", request.Headers["anthropic-beta"]);
        Assert.Equal("t-1", request.Headers["x-trace"]);
        Assert.Equal("o", request.Headers["x-from-object"]);
        Assert.Equal(ApiKey, request.Headers["x-api-key"]);

        // A header extra never becomes a body field.
        Assert.DoesNotContain(Keys(request.Json()), k => k is "header:anthropic-version" or "header:anthropic-beta" or "x-trace" or "headers");
    }

    [Fact]
    public async Task Request_BodyExtras_AreCopiedInLast_ReplaceAFieldOfTheSameName_AndSkipNullsAndClientFlags()
    {
        using var thinking = JsonDocument.Parse("""{"type":"enabled","budget_tokens":8000}""");
        var extras = new Dictionary<string, object?>
        {
            ["max_tokens"] = 1000,
            ["thinking"] = thinking.RootElement.Clone(),
            ["service_tier"] = "auto",
            ["metadata"] = null,
            ["streamUsage"] = false
        };
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler, ClaudeProfile(extras: extras));

        await Collect(client);

        var body = handler.Requests[0].Json();
        Assert.Equal(1000, body.GetProperty("max_tokens").GetInt32());
        AssertJson("""{"type":"enabled","budget_tokens":8000}""", body.GetProperty("thinking"));
        Assert.Equal("auto", body.GetProperty("service_tier").GetString());
        Assert.False(body.TryGetProperty("metadata", out _));
        // The Chat Completions client's own flag is not a wire field of this protocol.
        Assert.False(body.TryGetProperty("streamUsage", out _));
    }

    [Theory]
    [InlineData("auto", null)]
    [InlineData("none", """{"type":"none"}""")]
    [InlineData("required", """{"type":"any"}""")]
    [InlineData("Read", """{"type":"tool","name":"Read"}""")]
    public async Task Request_ToolChoice_FollowsTheToolMode_AndAutoIsLeftOut(string mode, string? expected)
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);
        ChatToolMode toolMode = mode switch
        {
            "auto" => ChatToolMode.Auto,
            "none" => ChatToolMode.None,
            "required" => ChatToolMode.RequireAny,
            _ => ChatToolMode.RequireSpecific(mode)
        };

        await Collect(client, options: new ChatOptions { Tools = [ReadTool()], ToolMode = toolMode });

        var body = handler.Requests[0].Json();
        if (expected is null)
        {
            Assert.False(body.TryGetProperty("tool_choice", out _));
        }
        else
        {
            Assert.Equal(expected, body.GetProperty("tool_choice").GetRawText());
            // tool_choice follows tools.
            Assert.Equal(["tools", "tool_choice"], Keys(body).SkipWhile(k => k != "tools").Take(2));
        }
    }

    [Fact]
    public async Task Request_Transcript_BecomesSystemAndMessages_WithToolResultsAndLaterSystemTextInAUserMessage()
    {
        var call = new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" });
        ChatMessage[] messages =
        [
            new(ChatRole.System, "First system text."),
            new(ChatRole.System, "Second system text."),
            new(ChatRole.User, "read it"),
            new(ChatRole.Assistant, [new TextContent("Reading."), call]),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "alpha"), new FunctionResultContent("call_2", new { lines = 3 })]),
            new(ChatRole.System, "A later system note."),
            new(ChatRole.User, "thanks")
        ];
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, messages);

        var body = handler.Requests[0].Json();
        Assert.Equal("First system text.\n\nSecond system text.", body.GetProperty("system").GetString());
        string[] expected =
        [
            """{"role":"user","content":[{"type":"text","text":"read it"}]}""",
            """{"role":"assistant","content":[{"type":"text","text":"Reading."},{"type":"tool_use","id":"call_1","name":"Read","input":{"file_path":"/p/a.txt"}}]}""",
            """{"role":"user","content":[{"type":"tool_result","tool_use_id":"call_1","content":"alpha"},{"type":"tool_result","tool_use_id":"call_2","content":"{\"lines\":3}"},{"type":"text","text":"A later system note."},{"type":"text","text":"thanks"}]}"""
        ];
        var actual = body.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            using var item = JsonDocument.Parse(expected[i]);
            Assert.True(JsonElement.DeepEquals(item.RootElement, actual[i]), $"messages[{i}] is {actual[i].GetRawText()}");
            AssertSameFieldOrder(item.RootElement, actual[i]);
        }
    }

    [Fact]
    public async Task Request_EmptyTextIsDropped_AnEmptiedMessageGoesToo_AndSameRoleMessagesMergeWithToolResultsFirst()
    {
        var call = new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" });
        ChatMessage[] messages =
        [
            new(ChatRole.User, "go"),
            // Only empty text: the message is dropped, so the two user messages around it merge.
            new(ChatRole.Assistant, [new TextContent(string.Empty)]),
            new(ChatRole.User, "  "),
            new(ChatRole.User, "again"),
            new(ChatRole.Assistant, [new TextContent("\n"), call]),
            // A user message before the results of the call: the results still lead the merged message.
            new(ChatRole.User, "and this"),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "alpha")])
        ];
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, messages);

        var request = handler.Requests[0];
        Assert.Equal(["user:text,text", "assistant:tool_use", "user:tool_result,text"], request.Shape());
        var messagesSent = request.Messages();
        Assert.Equal(["go", "again"], messagesSent[0].GetProperty("content").EnumerateArray().Select(b => b.GetProperty("text").GetString()));
        Assert.Equal("and this", messagesSent[2].GetProperty("content")[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Request_CallIdsTheApiRejects_MapToTheSameValidIdInTheCallAndItsResult_AndValidIdsStay()
    {
        ChatMessage[] messages =
        [
            new(ChatRole.User, "go"),
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("functions.Read:0", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" }),
                new FunctionCallContent("functions.Read:1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/b.txt" }),
                new FunctionCallContent("toolu_ok-1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/c.txt" })
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("functions.Read:0", "alpha"),
                new FunctionResultContent("functions.Read:1", "beta"),
                new FunctionResultContent("toolu_ok-1", "gamma")
            ])
        ];
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"), AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, messages);
        await Collect(client, messages);

        var request = handler.Requests[0];
        var ids = request.Blocks("tool_use").Select(b => b.GetProperty("id").GetString()!).ToList();
        Assert.Equal(ids, request.Blocks("tool_result").Select(b => b.GetProperty("tool_use_id").GetString()));
        Assert.All(ids, id => Assert.Matches("^[a-zA-Z0-9_-]+$", id));
        Assert.Matches("^functions_Read_0_[0-9a-f]{8}$", ids[0]);
        Assert.Matches("^functions_Read_1_[0-9a-f]{8}$", ids[1]);
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal("toolu_ok-1", ids[2]);
        // The same mapping on every request.
        Assert.Equal(request.Body, handler.Requests[1].Body);
    }

    [Theory]
    [InlineData("{\"file_path\":")]
    [InlineData("[1,2]")]
    [InlineData("")]
    public async Task Request_CallWhoseArgumentsAreNotAnObject_SendsAnEmptyInputObject(string raw)
    {
        var call = new FunctionCallContent("call_1", "Read") { RawRepresentation = raw };
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, [new(ChatRole.User, "go"), new(ChatRole.Assistant, [call]), new(ChatRole.Tool, [new FunctionResultContent("call_1", "x")])]);

        var toolUse = Assert.Single(handler.Requests[0].Blocks("tool_use"));
        Assert.Equal("{}", toolUse.GetProperty("input").GetRawText());
    }

    // ---- Stream events ----

    [Fact]
    public async Task Stream_LiveThinkingAndToolUse_StreamsReasoning_ThenEndsWithFinish_ProtectedData_Calls_AndUsage()
    {
        string sse = AnthropicFixtures.Read("live-thinking-tool-use");
        using var client = Client(ResponsesHandler.Streams(sse));

        var updates = await Collect(client);

        // The thinking block's start is an empty reasoning update, so the loop's thinking timer starts before any text.
        var first = Assert.IsType<TextReasoningContent>(Assert.Single(updates[0].Contents));
        Assert.Equal(string.Empty, first.Text);
        Assert.Null(first.ProtectedData);

        Assert.Equal(
            "Checking 9991: 97×103 = 9700+291 = 9991, so it factors neatly and isn't prime. Now I'll go ahead and call read_file on a.txt as requested.\n\n",
            ReasoningText(updates));
        Assert.Equal(string.Empty, Text(updates));

        // The finish reason, then exactly: the raw thinking blocks, the complete calls, usage.
        int finish = updates.FindIndex(u => u.FinishReason != null);
        Assert.Equal(ChatFinishReason.ToolCalls, updates[finish].FinishReason);
        Assert.Empty(updates[finish].Contents);
        Assert.Equal(updates.Count - 4, finish);
        Assert.All(updates.Take(finish), u => Assert.All(u.Contents, c => Assert.Null(Assert.IsType<TextReasoningContent>(c).ProtectedData)));

        var reasoning = Assert.IsType<TextReasoningContent>(Assert.Single(updates[finish + 1].Contents));
        Assert.Equal(string.Empty, reasoning.Text);
        using (var blocks = JsonDocument.Parse(reasoning.ProtectedData!))
        {
            var block = Assert.Single(blocks.RootElement.EnumerateArray());
            Assert.True(JsonElement.DeepEquals(Assert.Single(AnthropicFixtures.ThinkingBlocks(sse)), block));
            Assert.Equal(["type", "thinking", "signature"], Keys(block));
            Assert.StartsWith("CAQSkAcKEAgSGAI4AUIIdGhpbmtpbmcS", block.GetProperty("signature").GetString());
            Assert.EndsWith("GUUyB/d8WCoYAQ==", block.GetProperty("signature").GetString());
        }

        var call = Assert.IsType<FunctionCallContent>(Assert.Single(updates[finish + 2].Contents));
        Assert.Equal("toolu_013aeM6ZCs7C1mTPEnBw7dLe", call.CallId);
        Assert.Equal("read_file", call.Name);
        Assert.Equal("a.txt", call.Arguments!["path"]?.ToString());
        Assert.Null(call.Exception);

        var usage = Assert.IsType<UsageContent>(Assert.Single(updates[finish + 3].Contents)).Details;
        Assert.Equal(411, usage.InputTokenCount);
        Assert.Equal(0, usage.CachedInputTokenCount);
        Assert.Equal(204, usage.OutputTokenCount);
        Assert.Equal(153, usage.ReasoningTokenCount);
        Assert.Equal(615, usage.TotalTokenCount);

        // One message id and the client's origin on every update of the attempt.
        Assert.StartsWith("msg_", updates[0].MessageId);
        Assert.All(updates, u => Assert.Equal(updates[0].MessageId, u.MessageId));
        Assert.All(updates, u => Assert.Equal(client.Origin, u.AdditionalProperties![OriginKey]));
        Assert.All(updates, u => Assert.Equal(ChatRole.Assistant, u.Role));
        Assert.All(updates, u => Assert.Equal("claude-fixture", u.ModelId));
    }

    [Fact]
    public async Task Stream_LiveToolUseWithoutThinking_EmitsNoReasoning_AndTheCall()
    {
        using var client = Client(ResponsesHandler.Streams(AnthropicFixtures.Read("live-tool-use")));

        var updates = await Collect(client);

        Assert.DoesNotContain(updates, u => u.Contents.OfType<TextReasoningContent>().Any());
        Assert.Equal(ChatFinishReason.ToolCalls, updates.Single(u => u.FinishReason != null).FinishReason);
        var call = Assert.Single(Calls(updates));
        Assert.Equal("toolu_016dHrQQWaNJc32pusmjqmnU", call.CallId);
        Assert.Equal("a.txt", call.Arguments!["path"]?.ToString());
        var usage = Usage(updates);
        Assert.Equal(393, usage.InputTokenCount);
        Assert.Equal(50, usage.OutputTokenCount);
        Assert.Equal(0, usage.ReasoningTokenCount);
        Assert.Equal(443, usage.TotalTokenCount);
    }

    [Fact]
    public async Task Stream_TextDeltas_AreTextUpdates_EndTurnIsStop_AndUsageCountsCacheWritesAndReads()
    {
        using var client = Client(ResponsesHandler.Streams(AnthropicFixtures.Read("tool-loop-2")));

        var updates = await Collect(client);

        Assert.Equal(["a.txt says ", "alpha."], updates.SelectMany(u => u.Contents.OfType<TextContent>()).Select(t => t.Text));
        Assert.Equal("It says alpha.", ReasoningText(updates));
        Assert.Equal(ChatFinishReason.Stop, updates.Single(u => u.FinishReason != null).FinishReason);
        Assert.Empty(Calls(updates));

        // message_delta names only the output counts; the input counts of message_start stay.
        var usage = Usage(updates);
        Assert.Equal(50 + 30 + 1220, usage.InputTokenCount);
        Assert.Equal(1220, usage.CachedInputTokenCount);
        Assert.Equal(24, usage.OutputTokenCount);
        Assert.Equal(8, usage.ReasoningTokenCount);
        Assert.Equal(1324, usage.TotalTokenCount);
    }

    [Fact]
    public async Task Stream_UsageInMessageDelta_ReplacesTheCountsOfMessageStart()
    {
        using var client = Client(ResponsesHandler.Streams(AnthropicFixtures.Events(
            AnthropicFixtures.Start,
            AnthropicFixtures.MessageDelta("end_turn",
                """{"input_tokens":20,"cache_creation_input_tokens":5,"cache_read_input_tokens":7,"output_tokens":9}"""),
            AnthropicFixtures.Stop)));

        var usage = Usage(await Collect(client));

        Assert.Equal(32, usage.InputTokenCount);
        Assert.Equal(7, usage.CachedInputTokenCount);
        Assert.Equal(9, usage.OutputTokenCount);
        Assert.Null(usage.ReasoningTokenCount);
        Assert.Equal(41, usage.TotalTokenCount);
    }

    [Theory]
    [InlineData("end_turn", "stop")]
    [InlineData("stop_sequence", "stop")]
    [InlineData("tool_use", "tool_calls")]
    [InlineData("max_tokens", "length")]
    [InlineData("model_context_window_exceeded", "length")]
    [InlineData("refusal", "content_filter")]
    public async Task Stream_StopReason_GivesTheFinishReason(string stopReason, string expected)
    {
        using var client = Client(ResponsesHandler.Streams(AnthropicFixtures.TextStream("partial", stopReason)));

        var updates = await Collect(client);

        Assert.Equal(new ChatFinishReason(expected), updates.Single(u => u.FinishReason != null).FinishReason);
        Assert.Equal("partial", Text(updates));
    }

    [Fact]
    public async Task Stream_EndTurnWithACall_IsToolCalls()
    {
        using var client = Client(ResponsesHandler.Streams(AnthropicFixtures.Events(
            AnthropicFixtures.Start,
            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_1","name":"Read","input":{}}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{}"}}""",
            """{"type":"content_block_stop","index":0}""",
            AnthropicFixtures.MessageDelta("end_turn"),
            AnthropicFixtures.Stop)));

        var updates = await Collect(client);

        Assert.Equal(ChatFinishReason.ToolCalls, updates.Single(u => u.FinishReason != null).FinishReason);
        Assert.Equal("toolu_1", Assert.Single(Calls(updates)).CallId);
    }

    [Theory]
    [InlineData("pause_turn", "pause_turn")]
    [InlineData("something_new", "something_new")]
    [InlineData("null", "stop reason none")]
    public async Task Stream_AnyOtherStopReason_FailsTheTurn(string stopReason, string expected)
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.TextStream("partial", stopReason));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.Contains(expected, ex.Message);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", "overloaded_error: Overloaded")]
    [InlineData("""{"type":"error","error":{"type":"api_error"}}""", "api_error")]
    [InlineData("""{"type":"error","message":"Something broke."}""", "Something broke.")]
    [InlineData("""{"type":"error"}""", "no error details")]
    public async Task Stream_ErrorEvent_FailsTheTurn_QuotingTypeAndMessage_WithoutARetry(string error, string expected)
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Events(AnthropicFixtures.Start, error));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.EndsWith(": " + expected, ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Stream_EndsWithoutMessageStop_FailsTheTurn_AfterStreamingWhatArrived()
    {
        string sse = AnthropicFixtures.TextStream("This answer never ");
        sse = sse[..sse.IndexOf("event: message_stop", StringComparison.Ordinal)];
        var handler = ResponsesHandler.Streams(sse);
        using var client = Client(handler);
        var seen = new List<ChatResponseUpdate>();

        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Go)) seen.Add(update);
        });

        Assert.Contains("message_stop", ex.Message);
        Assert.Equal("This answer never ", Text(seen));
        Assert.DoesNotContain(seen, u => u.FinishReason != null);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Stream_EmptyBody_FailsTheTurn()
    {
        var handler = ResponsesHandler.Streams(string.Empty);
        using var client = Client(handler);

        await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Stream_MalformedJson_FailsTheTurn()
    {
        string stream = AnthropicFixtures.Events(AnthropicFixtures.Start) + "event: content_block_delta\ndata: {\"type\":\n\n";
        var handler = ResponsesHandler.Streams(stream);
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.Contains("malformed JSON", ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Stream_MalformedToolInput_KeepsTheRawText_AndSetsException()
    {
        using var client = Client(ResponsesHandler.Streams(AnthropicFixtures.Events(
            AnthropicFixtures.Start,
            """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_bad","name":"Read","input":{}}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"file_path\":\"/project/a.txt\""}}""",
            """{"type":"content_block_stop","index":0}""",
            AnthropicFixtures.MessageDelta("tool_use"),
            AnthropicFixtures.Stop)));

        var updates = await Collect(client);

        Assert.Equal(ChatFinishReason.ToolCalls, updates.Single(u => u.FinishReason != null).FinishReason);
        var call = Assert.Single(Calls(updates));
        Assert.Equal("toolu_bad", call.CallId);
        Assert.Equal("Read", call.Name);
        Assert.Null(call.Arguments);
        Assert.IsType<JsonException>(call.Exception);
        Assert.Equal("{\"file_path\":\"/project/a.txt\"", call.RawRepresentation);
    }

    [Fact]
    public async Task Stream_ToolUseWhoseInputArrivesOnlyInItsStart_KeepsThatInput_AndSeveralCallsKeepTheirOrder()
    {
        using var client = Client(ResponsesHandler.Streams(AnthropicFixtures.Events(
            AnthropicFixtures.Start,
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":"Reading both."}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_a","name":"Read","input":{"file_path":"/p/a.txt"}}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_b","name":"Read","input":{}}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"file_path\":\"/p/b.txt\"}"}}""",
            """{"type":"content_block_stop","index":2}""",
            AnthropicFixtures.MessageDelta("tool_use"),
            AnthropicFixtures.Stop)));

        var updates = await Collect(client);

        // Text that arrives in a block's start is text too.
        Assert.Equal("Reading both.", Text(updates));
        var calls = Calls(updates);
        Assert.Equal(["toolu_a", "toolu_b"], calls.Select(c => c.CallId));
        Assert.Equal(["/p/a.txt", "/p/b.txt"], calls.Select(c => c.Arguments!["file_path"]?.ToString()));
        Assert.Single(updates, u => u.Contents.OfType<FunctionCallContent>().Any());
    }

    [Fact]
    public async Task Stream_RedactedThinking_IsCapturedInReceivedOrder_WithoutAReasoningUpdateOfItsOwn()
    {
        string sse = AnthropicFixtures.Events(
            AnthropicFixtures.Start,
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"first"}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig-1"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"redacted_thinking","data":"EmwKAhgBEgy-redacted"}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"thinking_delta","thinking":"second"}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"signature_delta","signature":"sig-2"}}""",
            """{"type":"content_block_stop","index":2}""",
            """{"type":"content_block_start","index":3,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":3,"delta":{"type":"text_delta","text":"done"}}""",
            """{"type":"content_block_stop","index":3}""",
            AnthropicFixtures.MessageDelta("end_turn"),
            AnthropicFixtures.Stop);
        using var client = Client(ResponsesHandler.Streams(sse));

        var updates = await Collect(client);

        Assert.Equal("firstsecond", ReasoningText(updates));
        // Two thinking starts and two deltas; the redacted block streams nothing.
        Assert.Equal(4, updates.Count(u => u.Contents.OfType<TextReasoningContent>().Any(r => r.ProtectedData is null)));
        using var blocks = JsonDocument.Parse(ProtectedData(updates)!);
        Assert.Equal(
            """[{"type":"thinking","thinking":"first","signature":"sig-1"},{"type":"redacted_thinking","data":"EmwKAhgBEgy-redacted"},{"type":"thinking","thinking":"second","signature":"sig-2"}]""",
            blocks.RootElement.GetRawText());
    }

    [Fact]
    public async Task Stream_CallIdAlreadyInTheSession_IsReplacedByANewUniqueId()
    {
        var sessionCallIds = new HashSet<string>(StringComparer.Ordinal) { "toolu_016dHrQQWaNJc32pusmjqmnU" };
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("live-tool-use"), AnthropicFixtures.Read("live-thinking-tool-use"));
        using var client = Client(handler, sessionCallIds: sessionCallIds);
        Assert.Same(sessionCallIds, client.SessionCallIds);

        var reused = Assert.Single(Calls(await Collect(client)));
        var fresh = Assert.Single(Calls(await Collect(client)));

        Assert.NotEqual("toolu_016dHrQQWaNJc32pusmjqmnU", reused.CallId);
        Assert.False(string.IsNullOrWhiteSpace(reused.CallId));
        Assert.Equal("toolu_013aeM6ZCs7C1mTPEnBw7dLe", fresh.CallId);
        Assert.Equal(3, sessionCallIds.Count);
        Assert.Contains(reused.CallId, sessionCallIds);
    }

    [Fact]
    public async Task EachRequest_HasAFreshMessageId()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"), AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        var first = await Collect(client);
        var second = await Collect(client);

        Assert.False(string.IsNullOrEmpty(first[0].MessageId));
        Assert.NotEqual(first[0].MessageId, second[0].MessageId);
        // The provider's own message id is not used.
        Assert.NotEqual("msg_fixture_answer", first[0].MessageId);
    }

    // ---- Retry ----

    [Theory]
    [InlineData(529)]
    [InlineData(429)]
    public async Task Retry_OverloadedOrRateLimited_IsRetriedAfterRetryAfter_WithTheSameBody(int status)
    {
        var handler = new ResponsesHandler(
            () => ResponsesHandler.Status(status, """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", retryAfter: TimeSpan.Zero),
            () => ResponsesHandler.Sse(AnthropicFixtures.Read("answer")));
        // Without Retry-After the wait would be this backoff; the header's zero seconds must win.
        using var client = Client(handler, initialBackoff: TimeSpan.FromSeconds(60));

        var clock = Stopwatch.StartNew();
        var updates = await Collect(client);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"waited {clock.Elapsed}");
        Assert.Equal("Still alpha.", Text(updates));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        Assert.All(handler.Requests, r => Assert.Equal(ApiKey, r.Headers["x-api-key"]));
        Assert.All(updates, u => Assert.Equal(updates[0].MessageId, u.MessageId));
    }

    [Theory]
    [InlineData(529)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task Retry_TransientStatusOnEveryAttempt_ThrowsWithStatusAndBodyExcerpt(int status)
    {
        var handler = new ResponsesHandler(Enumerable.Repeat<Func<HttpResponseMessage>>(
            () => ResponsesHandler.Status(status, """{"type":"error","error":{"type":"overloaded_error","message":"upstream is down"}}"""), 3).ToArray());
        using var client = Client(handler, maxRetries: 2);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

        Assert.Equal((HttpStatusCode)status, ex.StatusCode);
        Assert.Contains($"HTTP {status}", ex.Message);
        Assert.Contains("upstream is down", ex.Message);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Retry_NetworkErrorAndConnectionDropBeforeTheFirstEvent_AreRetried()
    {
        var handler = new ResponsesHandler(
            () => throw new HttpRequestException("Connection refused"),
            () => ResponsesHandler.Sse(new PartStream([null])),
            () => ResponsesHandler.Sse(AnthropicFixtures.Read("answer")));
        using var client = Client(handler);

        Assert.Equal("Still alpha.", Text(await Collect(client)));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Retry_ConnectionDropAfterTheFirstEvent_IsNotRetried_AndFailsTheTurn()
    {
        var handler = new ResponsesHandler(
            () => ResponsesHandler.Sse(new PartStream(AnthropicFixtures.Events(AnthropicFixtures.Start), null)),
            () => ResponsesHandler.Sse(AnthropicFixtures.Read("answer")));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.IsType<IOException>(ex.InnerException);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    public async Task Retry_OtherStatus_IsNotRetried(int status)
    {
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(status,
            """{"type":"error","error":{"type":"invalid_request_error","message":"unsupported parameter"}}"""));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

        Assert.Equal((HttpStatusCode)status, ex.StatusCode);
        Assert.Contains("unsupported parameter", ex.Message);
        Assert.Single(handler.Requests);
        Assert.False(ContextOverflow.IsContextTooLong(ex));
    }

    [Fact]
    public async Task PromptTooLong_400_IsAContextTooLongRejection()
    {
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(400,
            """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 1000123 tokens > 1000000 maximum"}}"""));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

        Assert.Contains("prompt is too long: 1000123 tokens > 1000000 maximum", ex.Message);
        Assert.True(ContextOverflow.IsContextTooLong(ex));
        Assert.Single(handler.Requests);
    }

    // ---- Secrets ----

    [Fact]
    public async Task Secrets_ErrorBodyThatEchoesTheKey_IsRedactedInTheException()
    {
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(401,
            $$$"""{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key {{{ApiKey}}}"}}"""));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

        Assert.DoesNotContain(ApiKey, ex.ToString());
        Assert.Contains("[redacted]", ex.Message);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("stop")]
    public async Task Secrets_StreamFailureThatEchoesTheKey_IsRedactedInTheException(string kind)
    {
        string sse = kind == "error"
            ? AnthropicFixtures.Events(AnthropicFixtures.Start,
                $$$"""{"type":"error","error":{"type":"bad_{{{ApiKey}}}","message":"key {{{ApiKey}}} rejected"}}""")
            : AnthropicFixtures.TextStream("x", ApiKey);
        using var client = Client(ResponsesHandler.Streams(sse));

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.DoesNotContain(ApiKey, ex.ToString());
        Assert.Contains("[redacted]", ex.Message);
    }

    [Fact]
    public async Task Secrets_StreamErrorText_IsCappedAt1000Characters()
    {
        string message = new('m', 3000);
        using var client = Client(ResponsesHandler.Streams(AnthropicFixtures.Events(AnthropicFixtures.Start,
            $$$"""{"type":"error","error":{"type":"api_error","message":"{{{message}}}"}}""")));

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.Contains("api_error: " + new string('m', 1000), ex.Message);
        Assert.DoesNotContain(new string('m', 1001), ex.Message);
    }

    [Fact]
    public async Task Secrets_NoUpdateAndNoRequestBodyCarriesTheKey()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("live-thinking-tool-use"));
        using var client = Client(handler);

        var updates = await Collect(client);

        string dump = JsonSerializer.Serialize(updates.Select(u => new
        {
            u.MessageId,
            u.ModelId,
            Properties = u.AdditionalProperties,
            Contents = u.Contents.Select(c => c switch
            {
                TextReasoningContent r => r.Text + r.ProtectedData,
                TextContent t => t.Text,
                FunctionCallContent f => f.CallId + f.Name + f.RawRepresentation,
                _ => c.GetType().Name
            })
        }));
        Assert.DoesNotContain(ApiKey, dump);
        Assert.DoesNotContain(ApiKey, handler.Requests[0].Body);
        Assert.DoesNotContain(ApiKey, client.Metadata.ProviderUri?.ToString() ?? string.Empty);
    }

    // ---- Thinking replay (AD-3, current turn only) ----

    [Fact]
    public async Task Replay_CurrentTurn_SendsTheThinkingBlocksUnchanged_FirstInTheAssistantMessage()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("live-thinking-tool-use"), AnthropicFixtures.Read("answer"));
        using var client = Client(handler);
        var first = await Collect(client);
        string protectedData = ProtectedData(first)!;
        var call = Assert.Single(Calls(first));

        ChatMessage[] messages =
        [
            new(ChatRole.User, "go"),
            Assistant(client.Origin, new TextReasoningContent("readable summary that is never sent") { ProtectedData = protectedData }, call),
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "alpha")])
        ];
        await Collect(client, messages);

        var request = handler.Requests[1];
        Assert.Equal(["user:text", "assistant:thinking,tool_use", "user:tool_result"], request.Shape());
        var thinking = request.Messages()[1].GetProperty("content")[0];
        Assert.True(JsonElement.DeepEquals(Assert.Single(AnthropicFixtures.ThinkingBlocks(AnthropicFixtures.Read("live-thinking-tool-use"))), thinking));
        Assert.Equal(["type", "thinking", "signature"], Keys(thinking));
        Assert.DoesNotContain("readable summary that is never sent", request.Body);
        var toolUse = request.Messages()[1].GetProperty("content")[1];
        AssertJson("""{"type":"tool_use","id":"toolu_013aeM6ZCs7C1mTPEnBw7dLe","name":"read_file","input":{"path":"a.txt"}}""", toolUse);
    }

    [Fact]
    public async Task Replay_EarlierTurn_SendsNoThinking_ButKeepsItsTextCallsAndResults()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);
        string protectedData = LiveProtectedData();
        var call = new FunctionCallContent("toolu_1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" });

        ChatMessage[] messages =
        [
            new(ChatRole.User, "go"),
            Assistant(client.Origin, new TextReasoningContent(string.Empty) { ProtectedData = protectedData }, call),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")]),
            Assistant(client.Origin, new TextReasoningContent(string.Empty) { ProtectedData = protectedData }, new TextContent("It says alpha.")),
            new(ChatRole.User, "and now?")
        ];
        await Collect(client, messages);

        var request = handler.Requests[0];
        Assert.Equal(["user:text", "assistant:tool_use", "user:tool_result", "assistant:text", "user:text"], request.Shape());
        Assert.Empty(request.Blocks("thinking"));
        Assert.DoesNotContain("signature", request.Body);
    }

    [Theory]
    [InlineData("own", true)]
    [InlineData("own-other-case", true)]
    [InlineData("anthropic|claude-other|anthropic", false)]
    [InlineData("anthropic|claude-fixture|chat-completions", false)]
    [InlineData("anthropic|claude-fixture|anthropic", false)]
    [InlineData(null, false)]
    public async Task Replay_ThinkingGoesBackOnlyToTheOriginThatProducedIt(string? origin, bool sent)
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);
        origin = origin switch
        {
            "own" => client.Origin,
            "own-other-case" => client.Origin.ToUpperInvariant(),
            _ => origin
        };
        var call = new FunctionCallContent("toolu_1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" });

        await Collect(client,
        [
            new(ChatRole.User, "go"),
            Assistant(origin, new TextReasoningContent("readable thought") { ProtectedData = LiveProtectedData() }, call),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")])
        ]);

        var request = handler.Requests[0];
        Assert.Equal(sent ? 1 : 0, request.Blocks("thinking").Count);
        Assert.Equal(sent ? "assistant:thinking,tool_use" : "assistant:tool_use", request.Shape()[1]);
        Assert.DoesNotContain("readable thought", request.Body);
    }

    [Fact]
    public async Task Replay_OriginRestoredFromASessionFile_IsStillRecognised()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);
        using var stamp = JsonDocument.Parse(JsonSerializer.Serialize(client.Origin));
        var assistant = new ChatMessage(ChatRole.Assistant,
            [new TextReasoningContent(string.Empty) { ProtectedData = LiveProtectedData() }, new FunctionCallContent("toolu_1", "Read")])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [OriginKey] = stamp.RootElement.Clone() }
        };

        await Collect(client, [new(ChatRole.User, "go"), assistant, new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")])]);

        Assert.Single(handler.Requests[0].Blocks("thinking"));
    }

    [Fact]
    public async Task Replay_RedactedThinking_GoesBackWithTheThinkingInReceivedOrder()
    {
        const string blocks =
            """[{"type":"thinking","thinking":"first","signature":"sig-1"},{"type":"redacted_thinking","data":"EmwKAhgBEgy-redacted"},{"type":"thinking","thinking":"second","signature":"sig-2"}]""";
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client,
        [
            new(ChatRole.User, "go"),
            Assistant(client.Origin, new TextReasoningContent(string.Empty) { ProtectedData = blocks }, new TextContent("Reading."),
                new FunctionCallContent("toolu_1", "Read")),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")])
        ]);

        var content = handler.Requests[0].Messages()[1].GetProperty("content");
        Assert.Equal(blocks, "[" + string.Join(",", content.EnumerateArray().Take(3).Select(b => b.GetRawText())) + "]");
        Assert.Equal(["thinking", "redacted_thinking", "thinking", "text", "tool_use"],
            content.EnumerateArray().Select(b => b.GetProperty("type").GetString()));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"type\":\"thinking\"}")]
    [InlineData("[1,\"text\",null]")]
    [InlineData("[{\"type\":\"reasoning\",\"encrypted_content\":\"x\"}]")]
    public async Task Replay_ProtectedDataThatIsNotAThinkingBlockArray_IsLeftOut(string protectedData)
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client,
        [
            new(ChatRole.User, "go"),
            Assistant(client.Origin, new TextReasoningContent(string.Empty) { ProtectedData = protectedData }, new FunctionCallContent("toolu_1", "Read")),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")])
        ]);

        Assert.Equal(["user:text", "assistant:tool_use", "user:tool_result"], handler.Requests[0].Shape());
    }

    [Fact]
    public async Task Replay_RequestModelOverride_ChangesTheOrigin_SoThinkingOfTheProfileModelIsNotSent()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        var updates = await Collect(client,
        [
            new(ChatRole.User, "go"),
            Assistant(client.Origin, new TextReasoningContent(string.Empty) { ProtectedData = LiveProtectedData() }, new FunctionCallContent("toolu_1", "Read")),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")])
        ], new ChatOptions { ModelId = "claude-override" });

        Assert.Equal("claude-override", handler.Requests[0].Json().GetProperty("model").GetString());
        Assert.Empty(handler.Requests[0].Blocks("thinking"));
        Assert.All(updates, u => Assert.Equal(CustomProvider(Endpoint) + "|claude-override|anthropic", u.AdditionalProperties![OriginKey]));
    }

    // ---- Origin and metadata ----

    [Fact]
    public void Origin_AnthropicHostIsProviderAnthropic_AnyOtherHostIsCustomByEndpoint_SharedWithOriginFor()
    {
        using var http = new HttpClient(new ResponsesHandler());

        var official = ClaudeProfile("https://api.anthropic.com/", protocol: "Anthropic");
        using var client = new AnthropicMessagesClient(http, official);
        Assert.Equal("anthropic|claude-fixture|Anthropic", client.Origin);
        Assert.Equal(client.Origin, ChatCompletionsClient.OriginFor(official));
        Assert.Equal("anthropic", client.Provider);
        Assert.Equal("anthropic", client.Metadata.ProviderName);
        Assert.Equal("claude-fixture", client.Metadata.DefaultModelId);
        Assert.Equal(new Uri("https://api.anthropic.com/v1/messages"), client.Metadata.ProviderUri);
        Assert.Equal("Anthropic", client.Protocol);

        var gateway = ClaudeProfile("https://gw.example.com/");
        using var custom = new AnthropicMessagesClient(http, gateway);
        Assert.Equal(CustomProvider("https://gw.example.com") + "|claude-fixture|anthropic", custom.Origin);
        Assert.Equal(custom.Origin, ChatCompletionsClient.OriginFor(gateway));
        Assert.Equal("custom", custom.Provider);

        // The same model on Chat Completions is another origin.
        Assert.NotEqual(client.Origin, ChatCompletionsClient.OriginFor(official with { Protocol = "chat-completions" }));
    }

    [Fact]
    public void GetService_ReturnsTheClientItsMetadataAndTransport()
    {
        using var http = new HttpClient(new ResponsesHandler());
        using var client = new AnthropicMessagesClient(http, ClaudeProfile());

        Assert.Same(client, client.GetService(typeof(AnthropicMessagesClient)));
        Assert.Same(client, client.GetService(typeof(IChatClient)));
        Assert.Same(client.Metadata, client.GetService(typeof(ChatClientMetadata)));
        Assert.Same(http, client.GetService(typeof(HttpClient)));
        Assert.Null(client.GetService(typeof(ResponsesClient)));
    }

    // ---- GetResponseAsync ----

    [Fact]
    public async Task GetResponseAsync_AggregatesTheStreamIntoOneAssistantMessage()
    {
        string sse = AnthropicFixtures.Read("live-thinking-tool-use");
        using var client = Client(ResponsesHandler.Streams(sse));

        var response = await client.GetResponseAsync(Go);

        var message = Assert.Single(response.Messages);
        Assert.Equal(ChatRole.Assistant, message.Role);
        Assert.StartsWith("msg_", message.MessageId);
        Assert.Equal(client.Origin, message.AdditionalProperties![OriginKey]);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal(411, response.Usage!.InputTokenCount);
        Assert.Equal("claude-fixture", response.ModelId);

        Assert.Equal(2, message.Contents.Count);
        var reasoning = Assert.IsType<TextReasoningContent>(message.Contents[0]);
        Assert.StartsWith("Checking 9991:", reasoning.Text);
        using (var blocks = JsonDocument.Parse(reasoning.ProtectedData!))
        {
            Assert.True(JsonElement.DeepEquals(AnthropicFixtures.ThinkingBlocks(sse)[0], Assert.Single(blocks.RootElement.EnumerateArray())));
        }

        Assert.Equal("toolu_013aeM6ZCs7C1mTPEnBw7dLe", Assert.IsType<FunctionCallContent>(message.Contents[1]).CallId);
    }
}
