using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Providers;

/// <summary>
/// The Anthropic Messages protocol client against recorded streams (two of them live captures): what it sends, what
/// each stream event becomes, when it retries, how thinking blocks travel back, and that no key reaches an exception
/// message. Every profile here names its endpoint, so <c>ANTHROPIC_BASE_URL</c> is never read.
/// </summary>
public sealed class AnthropicMessagesClientTests
{
    private const string ApiKey = "sk-ant-fixture-key-0123456789";
    private const string Endpoint = "https://gw.example.com";
    private const string OriginKey = "cn.origin";

    private static readonly ChatMessage[] Go = [new(ChatRole.User, "go")];

    private static Profile ClaudeProfile() =>
        new(Model: "claude-fixture", Endpoint: Endpoint, ApiKey: ApiKey, Protocol: "anthropic", Effort: "high");

    private static AnthropicMessagesClient Client(ResponsesHandler handler, TimeSpan? initialBackoff = null) =>
        new(new HttpClient(handler), ClaudeProfile(), initialBackoff: initialBackoff ?? TimeSpan.Zero, disposeHttpClient: true);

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

    private static string Origin(IEnumerable<ChatResponseUpdate> updates) => (string)updates.First().AdditionalProperties![OriginKey]!;

    private static IEnumerable<string> Keys(JsonElement element) => element.EnumerateObject().Select(p => p.Name);

    private static AIFunction ReadTool() => AIFunctionFactory.Create((string file_path) => "contents", "Read", "Reads a file");

    private static ChatMessage Assistant(object? origin, params AIContent[] contents) => new(ChatRole.Assistant, contents)
    {
        AdditionalProperties = origin is null ? null : new AdditionalPropertiesDictionary { [OriginKey] = origin }
    };

    private static void AssertJson(string expected, JsonElement actual)
    {
        using var doc = JsonDocument.Parse(expected);
        Assert.True(JsonElement.DeepEquals(doc.RootElement, actual), $"actual: {actual.GetRawText()}");
    }

    /// <summary>The <c>custom:&lt;hash&gt;</c> origin provider of an endpoint that names no known provider.</summary>
    private static string CustomProvider(string endpoint) =>
        "custom:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));

    private static string LiveProtectedData() =>
        "[" + string.Join(",", AnthropicFixtures.ThinkingBlocks(AnthropicFixtures.Read("live-thinking-tool-use")).Select(b => b.GetRawText())) + "]";

    // ---- Request ----

    [Fact]
    public async Task Request_PostsTheTranscriptAsAlternatingMessages_ToTheEndpointsV1Messages_WithKeyAndVersion()
    {
        ChatMessage[] messages =
        [
            new(ChatRole.System, "First system text."),
            new(ChatRole.System, "Second system text."),
            new(ChatRole.User, "read a.txt"),
            // Only empty text: the message is dropped, so the user messages around it merge (and blank text goes too).
            new(ChatRole.Assistant, [new TextContent(string.Empty)]),
            new(ChatRole.User, "  "),
            new(ChatRole.User, "and b.txt"),
            new(ChatRole.Assistant,
            [
                new TextContent("Reading."),
                // An id the API rejects (Kimi's) maps to a valid one, in the call and its result alike.
                new FunctionCallContent("functions.Read:0", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" }),
                new FunctionCallContent("toolu_ok-1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/b.txt" }),
                // Arguments that are not a JSON object go as an empty input object.
                new FunctionCallContent("call_bad_1", "Read") { RawRepresentation = "{\"file_path\":" },
                new FunctionCallContent("call_bad_2", "Read") { RawRepresentation = "[1,2]" }
            ]),
            // A user message before the results of the calls: the results still lead the merged message.
            new(ChatRole.User, "and this"),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("functions.Read:0", "alpha"),
                new FunctionResultContent("toolu_ok-1", new Dictionary<string, object?> { ["lines"] = 3 }),
                new FunctionResultContent("call_bad_1", "x"),
                new FunctionResultContent("call_bad_2", "y")
            ]),
            // A later system message cannot change the system prompt; it is user text.
            new(ChatRole.System, "A later system note.")
        ];
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"), AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, messages, new ChatOptions { Tools = [ReadTool()] });
        await Collect(client, messages, new ChatOptions { Tools = [ReadTool()] });

        var request = handler.Requests[0];
        Assert.Equal("https://gw.example.com/v1/messages", request.Uri.AbsoluteUri);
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
        Assert.Equal("First system text.\n\nSecond system text.", body.GetProperty("system").GetString());
        AssertJson("""{"type":"adaptive","display":"summarized"}""", body.GetProperty("thinking"));
        AssertJson("""{"effort":"high"}""", body.GetProperty("output_config"));

        var tool = Assert.Single(body.GetProperty("tools").EnumerateArray());
        Assert.Equal("Read", tool.GetProperty("name").GetString());
        Assert.Equal("Reads a file", tool.GetProperty("description").GetString());
        Assert.True(JsonElement.DeepEquals(ReadTool().JsonSchema, tool.GetProperty("input_schema")));

        string mapped = request.Blocks("tool_use")[0].GetProperty("id").GetString()!;
        Assert.Matches("^functions_Read_0_[0-9a-f]{8}$", mapped);
        AssertJson($$$"""
            [
              {"role":"user","content":[{"type":"text","text":"read a.txt"},{"type":"text","text":"and b.txt"}]},
              {"role":"assistant","content":[
                {"type":"text","text":"Reading."},
                {"type":"tool_use","id":"{{{mapped}}}","name":"Read","input":{"file_path":"/p/a.txt"}},
                {"type":"tool_use","id":"toolu_ok-1","name":"Read","input":{"file_path":"/p/b.txt"}},
                {"type":"tool_use","id":"call_bad_1","name":"Read","input":{}},
                {"type":"tool_use","id":"call_bad_2","name":"Read","input":{}}]},
              {"role":"user","content":[
                {"type":"tool_result","tool_use_id":"{{{mapped}}}","content":"alpha"},
                {"type":"tool_result","tool_use_id":"toolu_ok-1","content":"{\"lines\":3}"},
                {"type":"tool_result","tool_use_id":"call_bad_1","content":"x"},
                {"type":"tool_result","tool_use_id":"call_bad_2","content":"y"},
                {"type":"text","text":"and this"},
                {"type":"text","text":"A later system note."}]}
            ]
            """, body.GetProperty("messages"));

        // The same mapping on every request.
        Assert.Equal(request.Body, handler.Requests[1].Body);
    }

    [Fact]
    public async Task Request_ToolResultOfATypeWithNoMetadata_GoesAsItsTextInItsPlace()
    {
        using var fallback = TestJson.ExpectTextFallback();
        ChatMessage[] messages =
        [
            new(ChatRole.User, "read a.txt"),
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("toolu_1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" }),
                new FunctionCallContent("toolu_2", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/b.txt" })
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("toolu_1", new TestJson.Opaque()),
                new FunctionResultContent("toolu_2", new Dictionary<string, object?> { ["lines"] = new TestJson.Opaque() })
            ])
        ];
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, messages, new ChatOptions { Tools = [ReadTool()] });

        Assert.Equal(["\"opaque value\"", """{"lines":"opaque value"}"""],
            handler.Requests[0].Blocks("tool_result").Select(block => block.GetProperty("content").GetString()));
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

    // ---- Stream events ----

    [Theory]
    [InlineData("live-thinking-tool-use", "", "tool_calls", "toolu_013aeM6ZCs7C1mTPEnBw7dLe", 411, 0, 204, 153, "thinking,tool_use")]
    [InlineData("live-tool-use", "", "tool_calls", "toolu_016dHrQQWaNJc32pusmjqmnU", 393, 0, 50, 0, null)]
    // Usage counts cache writes and reads as input; message_delta names only the output counts, so message_start's stay.
    [InlineData("tool-loop-2", "a.txt says alpha.", "stop", null, 50 + 30 + 1220, 1220, 24, 8, "thinking,text")]
    public async Task Stream_RecordedTurn_StreamsTextAndThinking_ThenEndsWithFinish_ProtectedData_Calls_AndUsage(string fixture,
        string text, string finishReason, string? callId, int inputTokens, int cachedTokens, int outputTokens, int reasoningTokens,
        string? recordedOrder)
    {
        string sse = AnthropicFixtures.Read(fixture);
        var thinkingBlocks = AnthropicFixtures.ThinkingBlocks(sse);
        using var client = Client(ResponsesHandler.Streams(sse));

        var updates = await Collect(client);

        Assert.Equal(text, Text(updates));
        Assert.Equal(string.Concat(thinkingBlocks.Select(b => b.GetProperty("thinking").GetString())), ReasoningText(updates));

        // A thinking block's start is an empty reasoning update, so the loop's thinking timer starts before any text.
        if (thinkingBlocks.Count > 0)
            Assert.Equal(string.Empty, Assert.IsType<TextReasoningContent>(Assert.Single(updates[0].Contents)).Text);

        // The finish reason, then exactly: the raw thinking blocks (when there are any), the complete calls, usage.
        int finish = updates.FindIndex(u => u.FinishReason != null);
        Assert.Equal(new ChatFinishReason(finishReason), updates[finish].FinishReason);
        Assert.Empty(updates[finish].Contents);
        Assert.Equal(updates.Count - 2 - (thinkingBlocks.Count > 0 ? 1 : 0) - (callId is null ? 0 : 1), finish);
        Assert.All(updates.Take(finish), u => Assert.All(u.Contents, c =>
            Assert.True(c is TextContent or TextReasoningContent { ProtectedData: null }, c.GetType().Name)));

        if (thinkingBlocks.Count > 0)
        {
            var reasoning = Assert.IsType<TextReasoningContent>(Assert.Single(updates[finish + 1].Contents));
            Assert.Equal(string.Empty, reasoning.Text);
            // Every block in arrival order: the thinking block as it arrived, stubs for the text and the tool_use.
            using var blocks = JsonDocument.Parse(reasoning.ProtectedData!);
            var recorded = blocks.RootElement.EnumerateArray().ToList();
            Assert.Equal(recordedOrder!.Split(','), recorded.Select(b => b.GetProperty("type").GetString()));
            Assert.True(JsonElement.DeepEquals(Assert.Single(thinkingBlocks), Assert.Single(recorded, b => b.GetProperty("type").GetString() == "thinking")));
            Assert.All(recorded.Where(b => b.GetProperty("type").GetString() == "text"),
                b => AssertJson($$"""{"type":"text","length":{{text.Length}}}""", b));
            Assert.All(recorded.Where(b => b.GetProperty("type").GetString() == "tool_use"), b => AssertJson("""{"type":"tool_use"}""", b));
        }
        else
        {
            Assert.Null(recordedOrder);
            Assert.Null(ProtectedData(updates));
        }

        if (callId is null)
        {
            Assert.Empty(Calls(updates));
        }
        else
        {
            var call = Assert.IsType<FunctionCallContent>(Assert.Single(updates[^2].Contents));
            Assert.Equal(callId, call.CallId);
            Assert.Equal("read_file", call.Name);
            Assert.Equal("a.txt", call.Arguments!["path"]?.ToString());
            Assert.Null(call.Exception);
        }

        var usage = Assert.IsType<UsageContent>(Assert.Single(updates[^1].Contents)).Details;
        Assert.Equal(inputTokens, usage.InputTokenCount);
        Assert.Equal(cachedTokens, usage.CachedInputTokenCount);
        Assert.Equal(outputTokens, usage.OutputTokenCount);
        Assert.Equal(reasoningTokens, usage.ReasoningTokenCount);
        Assert.Equal(inputTokens + outputTokens, usage.TotalTokenCount);

        // One message id and the client's origin on every update of the attempt.
        Assert.False(string.IsNullOrEmpty(updates[0].MessageId));
        Assert.All(updates, u => Assert.Equal(updates[0].MessageId, u.MessageId));
        Assert.All(updates, u => Assert.Equal(CustomProvider(Endpoint) + "|claude-fixture|anthropic", u.AdditionalProperties![OriginKey]));
        Assert.All(updates, u => Assert.Equal(ChatRole.Assistant, u.Role));
        Assert.All(updates, u => Assert.Equal("claude-fixture", u.ModelId));
    }

    [Theory]
    [InlineData("end_turn", "stop")]
    [InlineData("stop_sequence", "stop")]
    [InlineData("tool_use", "tool_calls")]
    [InlineData("max_tokens", "length")]
    [InlineData("model_context_window_exceeded", "length")]
    [InlineData("refusal", "content_filter")]
    [InlineData("pause_turn", null)]
    [InlineData("null", null)]
    [InlineData("error", null)]
    [InlineData("no_message_stop", null)]
    [InlineData("empty", null)]
    [InlineData("malformed", null)]
    public async Task Stream_StopReason_GivesTheFinishReason_OrFailsTheTurn_AfterStreamingWhatArrived(string kind, string? finishReason)
    {
        string partial = AnthropicFixtures.TextStream("partial");
        string sse = kind switch
        {
            "error" => AnthropicFixtures.Events(AnthropicFixtures.Start,
                """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""),
            "no_message_stop" => partial[..partial.IndexOf("event: message_stop", StringComparison.Ordinal)],
            "empty" => string.Empty,
            "malformed" => AnthropicFixtures.Events(AnthropicFixtures.Start) + "event: content_block_delta\ndata: {\"type\":\n\n",
            _ => AnthropicFixtures.TextStream("partial", kind)
        };
        var handler = ResponsesHandler.Streams(sse);
        using var client = Client(handler);
        var seen = new List<ChatResponseUpdate>();

        async Task Read()
        {
            await foreach (var update in client.GetStreamingResponseAsync(Go)) seen.Add(update);
        }

        if (finishReason is null)
        {
            await Assert.ThrowsAsync<TurnFailureException>(Read);
            Assert.DoesNotContain(seen, u => u.FinishReason != null);
        }
        else
        {
            await Read();
            Assert.Equal(new ChatFinishReason(finishReason), seen.Single(u => u.FinishReason != null).FinishReason);
        }

        Assert.Equal(kind is "error" or "empty" or "malformed" ? string.Empty : "partial", Text(seen));
        // The outcome came with or after the first event, so the request is not sent again.
        Assert.Single(handler.Requests);
    }

    [Theory]
    // Input that arrives only in the block's start is kept.
    [InlineData("""{"file_path":"/p/a.txt"}""", "", "tool_use", "/p/a.txt")]
    // Deltas build the input; end_turn with calls is still a tool-call turn.
    [InlineData("{}", """{"file_path":"/p/a.txt"}""", "end_turn", "/p/a.txt")]
    // Input that is not JSON keeps its raw text for the repair loop.
    [InlineData("{}", "{\"file_path\":\"/p/a.txt\"", "tool_use", null)]
    public async Task Stream_ToolUse_IsAssembledFromItsStartAndDeltas_IntoCompleteCallsInOrder(string startInput, string partialJson,
        string stopReason, string? path)
    {
        var events = new List<string>
        {
            AnthropicFixtures.Start,
            // Text that arrives in a block's start is text too.
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":"Reading both."}}""",
            """{"type":"content_block_stop","index":0}""",
            $$$"""{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_a","name":"Read","input":{{{startInput}}}}}"""
        };
        if (partialJson.Length > 0)
            events.Add($$$"""{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":{{{JsonSerializer.Serialize(partialJson, TestJson.Options)}}}}}""");
        events.AddRange(
        [
            """{"type":"content_block_stop","index":1}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_b","name":"Read","input":{}}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"file_path\":\"/p/b.txt\"}"}}""",
            """{"type":"content_block_stop","index":2}""",
            AnthropicFixtures.MessageDelta(stopReason),
            AnthropicFixtures.Stop
        ]);
        using var client = Client(ResponsesHandler.Streams(AnthropicFixtures.Events([.. events])));

        var updates = await Collect(client);

        Assert.Equal("Reading both.", Text(updates));
        Assert.Equal(ChatFinishReason.ToolCalls, updates.Single(u => u.FinishReason != null).FinishReason);
        // Both calls, in their order, in one update.
        Assert.Single(updates, u => u.Contents.OfType<FunctionCallContent>().Any());
        var calls = Calls(updates);
        Assert.Equal(["toolu_a", "toolu_b"], calls.Select(c => c.CallId));
        Assert.Equal("/p/b.txt", calls[1].Arguments!["file_path"]?.ToString());
        if (path is null)
        {
            Assert.Null(calls[0].Arguments);
            Assert.IsType<JsonException>(calls[0].Exception);
            Assert.Equal(partialJson, calls[0].RawRepresentation);
        }
        else
        {
            Assert.Null(calls[0].Exception);
            Assert.Equal(path, calls[0].Arguments!["file_path"]?.ToString());
        }
    }

    // ---- Thinking replay (AD-3, current turn only) ----

    [Fact]
    public async Task RedactedThinking_IsCapturedInReceivedOrder_WithoutAReasoningUpdate_AndGoesBackWithTheThinking()
    {
        const string blocks =
            """[{"type":"thinking","thinking":"first","signature":"sig-1"},{"type":"redacted_thinking","data":"EmwKAhgBEgy-redacted"},{"type":"thinking","thinking":"second","signature":"sig-2"}]""";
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
            """{"type":"content_block_start","index":3,"content_block":{"type":"tool_use","id":"toolu_1","name":"Read","input":{}}}""",
            """{"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"{}"}}""",
            """{"type":"content_block_stop","index":3}""",
            AnthropicFixtures.MessageDelta("tool_use"),
            AnthropicFixtures.Stop);
        var handler = ResponsesHandler.Streams(sse, AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        var updates = await Collect(client);

        Assert.Equal("firstsecond", ReasoningText(updates));
        // Two thinking starts and two deltas; the redacted block streams nothing.
        Assert.Equal(4, updates.Count(u => u.Contents.OfType<TextReasoningContent>().Any(r => r.ProtectedData is null)));
        string protectedData = ProtectedData(updates)!;
        Assert.Equal(blocks[..^1] + """,{"type":"tool_use"}]""", protectedData);

        await Collect(client,
        [
            new(ChatRole.User, "go"),
            Assistant(Origin(updates), new TextReasoningContent(string.Empty) { ProtectedData = protectedData }, new TextContent("Reading."),
                Assert.Single(Calls(updates))),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")])
        ]);

        var content = handler.Requests[1].Messages()[1].GetProperty("content");
        Assert.Equal(blocks, "[" + string.Join(",", content.EnumerateArray().Take(3).Select(b => b.GetRawText())) + "]");
        Assert.Equal(["thinking", "redacted_thinking", "thinking", "text", "tool_use"],
            content.EnumerateArray().Select(b => b.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task Replay_CurrentTurnsThinkingGoesFirstAndUnchanged_EarlierTurnsThinkingIsDropped()
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("live-thinking-tool-use"), AnthropicFixtures.Read("answer"));
        using var client = Client(handler);
        var first = await Collect(client);
        string origin = Origin(first);
        var call = Assert.Single(Calls(first));
        var earlierCall = new FunctionCallContent("toolu_1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" });

        ChatMessage[] messages =
        [
            new(ChatRole.User, "go"),
            Assistant(origin, new TextReasoningContent(string.Empty) { ProtectedData = LiveProtectedData() }, earlierCall),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")]),
            Assistant(origin, new TextReasoningContent(string.Empty) { ProtectedData = LiveProtectedData() }, new TextContent("It says alpha.")),
            new(ChatRole.User, "now read it"),
            Assistant(origin, new TextReasoningContent("readable summary that is never sent") { ProtectedData = ProtectedData(first) }, call),
            new(ChatRole.Tool, [new FunctionResultContent(call.CallId, "alpha")])
        ];
        await Collect(client, messages);

        var request = handler.Requests[1];
        Assert.Equal(
            ["user:text", "assistant:tool_use", "user:tool_result", "assistant:text", "user:text", "assistant:thinking,tool_use", "user:tool_result"],
            request.Shape());
        var thinking = Assert.Single(request.Blocks("thinking"));
        Assert.True(JsonElement.DeepEquals(Assert.Single(AnthropicFixtures.ThinkingBlocks(AnthropicFixtures.Read("live-thinking-tool-use"))), thinking));
        Assert.Equal(["type", "thinking", "signature"], Keys(thinking));
        Assert.DoesNotContain("readable summary that is never sent", request.Body);
        AssertJson("""{"type":"tool_use","id":"toolu_013aeM6ZCs7C1mTPEnBw7dLe","name":"read_file","input":{"path":"a.txt"}}""",
            request.Messages()[5].GetProperty("content")[1]);
    }

    /// <summary>
    ///     Each block of an assistant message's content as <c>type</c>, <c>text:&lt;text&gt;</c> or <c>tool_use:&lt;id&gt;</c>,
    ///     so a test can compare the replayed order.
    /// </summary>
    private static List<string> Describe(JsonElement content) => content.EnumerateArray().Select(b => b.GetProperty("type").GetString() switch
    {
        "text" => "text:" + b.GetProperty("text").GetString(),
        "tool_use" => "tool_use:" + b.GetProperty("id").GetString(),
        var type => type!
    }).ToList();

    private static FunctionCallContent ReadCall(int n) =>
        new($"toolu_{n}", "Read", new Dictionary<string, object?> { ["file_path"] = $"/p/{n}.txt" });

    [Fact]
    public async Task Replay_BlocksThatArrivedInAnyOrder_AreRecordedAsStubs_AndGoBackInThatOrder_WithTheThinkingUnchanged()
    {
        const string thinking = """{"type":"thinking","thinking":"plan","signature":"sig-1"}""";
        string sse = AnthropicFixtures.Events(
            AnthropicFixtures.Start,
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"A"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
            """{"type":"content_block_delta","index":1,"delta":{"type":"thinking_delta","thinking":"plan"}}""",
            """{"type":"content_block_delta","index":1,"delta":{"type":"signature_delta","signature":"sig-1"}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_1","name":"Read","input":{}}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"file_path\":\"/p/1.txt\"}"}}""",
            """{"type":"content_block_stop","index":2}""",
            """{"type":"content_block_start","index":3,"content_block":{"type":"text","text":"B"}}""",
            """{"type":"content_block_stop","index":3}""",
            AnthropicFixtures.MessageDelta("tool_use"),
            AnthropicFixtures.Stop);
        var handler = ResponsesHandler.Streams(sse, AnthropicFixtures.Read("answer"));
        using var client = Client(handler);

        var updates = await Collect(client);

        string protectedData = ProtectedData(updates)!;
        Assert.Equal($$"""[{"type":"text","length":1},{{thinking}},{"type":"tool_use"},{"type":"text","length":1}]""", protectedData);

        // Stored as the loop commits a round: one reasoning item with the protected data, all text, then the calls.
        await Collect(client,
        [
            new(ChatRole.User, "go"),
            Assistant(Origin(updates), new TextReasoningContent("plan") { ProtectedData = protectedData }, new TextContent(Text(updates)),
                Assert.Single(Calls(updates))),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")])
        ]);

        var content = handler.Requests[1].Messages()[1].GetProperty("content");
        Assert.Equal(["text:A", "thinking", "tool_use:toolu_1", "text:B"], Describe(content));
        Assert.Equal(thinking, content[1].GetRawText());
        AssertJson("""{"type":"tool_use","id":"toolu_1","name":"Read","input":{"file_path":"/p/1.txt"}}""", content[2]);
    }

    [Theory]
    // The stub lengths match the text: it is split between the stubs.
    [InlineData("AB", 1, "text:A,thinking,tool_use:toolu_1,text:B")]
    // They do not: the whole text goes at the first text stub, the later one gives nothing.
    [InlineData("ABC", 1, "text:ABC,thinking,tool_use:toolu_1")]
    [InlineData("", 1, "thinking,tool_use:toolu_1")]
    // More calls than tool_use stubs: the stub takes the first, the rest go last.
    [InlineData("AB", 3, "text:A,thinking,tool_use:toolu_1,text:B,tool_use:toolu_2,tool_use:toolu_3")]
    // Fewer: a stub without a call gives nothing.
    [InlineData("AB", 0, "text:A,thinking,text:B")]
    public async Task Replay_TextOrCallsThatNoLongerMatchTheStubs_FallBack_WithoutLosingAnything(string text, int callCount, string expected)
    {
        const string protectedData =
            """[{"type":"text","length":1},{"type":"thinking","thinking":"plan","signature":"sig-1"},{"type":"tool_use"},{"type":"text","length":1}]""";
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"), AnthropicFixtures.Read("answer"));
        using var client = Client(handler);
        string origin = Origin(await Collect(client));
        var calls = Enumerable.Range(1, callCount).Select(ReadCall).ToList();
        var contents = new List<AIContent> { new TextReasoningContent(string.Empty) { ProtectedData = protectedData }, new TextContent(text) };
        contents.AddRange(calls);
        List<ChatMessage> messages = [new(ChatRole.User, "go"), Assistant(origin, [.. contents])];
        // Without calls the assistant message ends the transcript, so it stays in the current turn.
        if (calls.Count > 0)
            messages.Add(new(ChatRole.Tool, calls.Select(c => (AIContent)new FunctionResultContent(c.CallId, "alpha")).ToList()));

        await Collect(client, messages);

        Assert.Equal(expected.Split(','), Describe(handler.Requests[1].Messages()[1].GetProperty("content")));
    }

    [Theory]
    // History written before stubs were recorded: the old order.
    [InlineData(false, true, "thinking,text:Reading.,tool_use:toolu_1")]
    // Stubs, but the thinking does not go back (another origin): no signature is at stake, so the old order without it.
    [InlineData(true, false, "text:Reading.,tool_use:toolu_1")]
    public async Task Replay_WithoutStubsOrWithoutTheThinking_KeepsTheOldOrder(bool stubs, bool sameOrigin, string expected)
    {
        string thinkingOnly = LiveProtectedData();
        string protectedData = stubs ? thinkingOnly[..^1] + """,{"type":"tool_use"},{"type":"text","length":8}]""" : thinkingOnly;
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"), AnthropicFixtures.Read("answer"));
        using var client = Client(handler);
        string origin = Origin(await Collect(client));

        await Collect(client,
        [
            new(ChatRole.User, "go"),
            Assistant(sameOrigin ? origin : "anthropic|claude-other|anthropic",
                new TextReasoningContent(string.Empty) { ProtectedData = protectedData }, new TextContent("Reading."), ReadCall(1)),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")])
        ]);

        var content = handler.Requests[1].Messages()[1].GetProperty("content");
        Assert.Equal(expected.Split(','), Describe(content));
        if (sameOrigin)
        {
            // What the client sent before stubs: the thinking as it arrived, the text, the call.
            AssertJson("[" + thinkingOnly[1..^1] + """,{"type":"text","text":"Reading."},""" +
                """{"type":"tool_use","id":"toolu_1","name":"Read","input":{"file_path":"/p/1.txt"}}]""", content);
        }
    }

    [Theory]
    [InlineData("own", false, null, true)]
    [InlineData("own-other-case", false, null, true)]
    [InlineData("model:claude-other", false, null, false)]
    [InlineData("other-protocol", false, null, false)]
    [InlineData("anthropic|claude-fixture|anthropic", false, null, false)]
    [InlineData(null, false, null, false)]
    // A stamp restored from a session file is a JsonElement.
    [InlineData("own", true, null, true)]
    // A request that names another model is another origin.
    [InlineData("own", false, "claude-override", false)]
    [InlineData("model:claude-override", false, "claude-override", true)]
    public async Task Replay_ThinkingGoesBackOnlyToTheOriginThatProducedIt(string? kind, bool restored, string? modelId, bool sent)
    {
        var handler = ResponsesHandler.Streams(AnthropicFixtures.Read("answer"), AnthropicFixtures.Read("answer"));
        using var client = Client(handler);
        string own = Origin(await Collect(client));
        string WithModel(string model) => own.Replace("|claude-fixture|", $"|{model}|", StringComparison.Ordinal);
        string? origin = kind switch
        {
            "own" => own,
            "own-other-case" => own.ToUpperInvariant(),
            "other-protocol" => own[..own.LastIndexOf('|')] + "|chat-completions",
            { } k when k.StartsWith("model:", StringComparison.Ordinal) => WithModel(k["model:".Length..]),
            _ => kind
        };
        using var stamp = JsonDocument.Parse(JsonSerializer.Serialize(origin, TestJson.Options));
        var call = new FunctionCallContent("toolu_1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" });

        var updates = await Collect(client,
        [
            new(ChatRole.User, "go"),
            Assistant(restored ? stamp.RootElement.Clone() : origin,
                new TextReasoningContent("readable thought") { ProtectedData = LiveProtectedData() }, call),
            new(ChatRole.Tool, [new FunctionResultContent("toolu_1", "alpha")])
        ], new ChatOptions { ModelId = modelId });

        var request = handler.Requests[1];
        Assert.Equal(modelId ?? "claude-fixture", request.Json().GetProperty("model").GetString());
        Assert.All(updates, u => Assert.Equal(WithModel(modelId ?? "claude-fixture"), u.AdditionalProperties![OriginKey]));
        Assert.Equal(sent ? 1 : 0, request.Blocks("thinking").Count);
        Assert.Equal(sent ? "assistant:thinking,tool_use" : "assistant:tool_use", request.Shape()[1]);
        Assert.DoesNotContain("readable thought", request.Body);
    }

    // ---- Retry and errors ----

    [Theory]
    [InlineData(529, "Overloaded", true, false)]
    [InlineData(429, "Rate limited", true, false)]
    [InlineData(400, "prompt is too long: 1000123 tokens > 1000000 maximum", false, true)]
    [InlineData(400, "unsupported parameter", false, false)]
    public async Task Retry_OverloadedOrRateLimited_IsRetriedAfterRetryAfter_WithTheSameBody_AndAnyOtherStatusIsNot(int status,
        string message, bool retried, bool contextTooLong)
    {
        var handler = new ResponsesHandler(
            () => ResponsesHandler.Status(status, $$$"""{"type":"error","error":{"type":"some_error","message":"{{{message}}}"}}""",
                retryAfter: TimeSpan.Zero),
            () => ResponsesHandler.Sse(AnthropicFixtures.Read("answer")));
        // Without Retry-After the wait would be this backoff; the header's zero seconds must win.
        using var client = Client(handler, initialBackoff: TimeSpan.FromSeconds(60));
        var clock = Stopwatch.StartNew();

        if (retried)
        {
            var updates = await Collect(client);

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"waited {clock.Elapsed}");
            Assert.Equal("Still alpha.", Text(updates));
            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
            Assert.All(handler.Requests, r => Assert.Equal(ApiKey, r.Headers["x-api-key"]));
            Assert.All(updates, u => Assert.Equal(updates[0].MessageId, u.MessageId));
        }
        else
        {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

            Assert.Equal((HttpStatusCode)status, ex.StatusCode);
            Assert.Contains(message, ex.Message);
            Assert.Single(handler.Requests);
            Assert.Equal(contextTooLong, ContextOverflow.IsContextTooLong(ex));
        }
    }

    [Theory]
    [InlineData("rate_limit_error", 3, true)]
    [InlineData("api_error", 3, true)]
    [InlineData("timeout_error", 3, true)]
    [InlineData("overloaded_error", 3, true)]
    [InlineData("invalid_request_error", 3, false)]
    // The retries are spent: the event fails the turn as any error event does.
    [InlineData("overloaded_error", 0, false)]
    public async Task Retry_ErrorEventAsTheFirstEvent_OfATransientType_IsRetriedWithTheSameBody_AndAnyOtherFailsTheTurn(string type,
        int maxRetries, bool retried)
    {
        string error = AnthropicFixtures.Events($$$"""{"type":"error","error":{"type":"{{{type}}}","message":"Try again"}}""");
        var handler = ResponsesHandler.Streams(error, AnthropicFixtures.Read("answer"));
        using var client = new AnthropicMessagesClient(new HttpClient(handler), ClaudeProfile(), maxRetries, TimeSpan.Zero, disposeHttpClient: true);

        if (retried)
        {
            var updates = await Collect(client);

            Assert.Equal("Still alpha.", Text(updates));
            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        }
        else
        {
            var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

            Assert.Equal($"Anthropic stream error: {type}: Try again", ex.Message);
            Assert.Single(handler.Requests);
        }
    }

    // ---- Secrets ----

    [Theory]
    [InlineData("http")]
    [InlineData("error")]
    [InlineData("stop")]
    public async Task Secrets_KeyEchoedInAnErrorBodyOrAStreamFailure_IsRedactedInTheException(string kind)
    {
        var handler = kind switch
        {
            "http" => new ResponsesHandler(() => ResponsesHandler.Status(401,
                $$$"""{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key {{{ApiKey}}}"}}""")),
            "error" => ResponsesHandler.Streams(AnthropicFixtures.Events(AnthropicFixtures.Start,
                $$$"""{"type":"error","error":{"type":"bad_{{{ApiKey}}}","message":"key {{{ApiKey}}} rejected"}}""")),
            _ => ResponsesHandler.Streams(AnthropicFixtures.TextStream("x", ApiKey))
        };
        using var client = Client(handler);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Collect(client));

        Assert.IsType(kind == "http" ? typeof(HttpRequestException) : typeof(TurnFailureException), ex);
        Assert.DoesNotContain(ApiKey, ex.ToString());
        Assert.Contains("[redacted]", ex.Message);
    }
}
