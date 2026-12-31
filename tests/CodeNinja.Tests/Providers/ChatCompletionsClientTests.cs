using System.Net;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Providers;

/// <summary>
/// The Chat Completions protocol client over a recording handler: the origin stamp, what each chunk becomes (text,
/// reasoning, complete tool calls with session-unique ids, usage), reasoning replay, what goes on the wire, when a
/// stream completes or fails the turn, and when a request is retried.
/// </summary>
public class ChatCompletionsClientTests
{
    private const string OriginKey = "cn.origin";
    private const string DeepSeek = "https://api.deepseek.com/v1";

    private static readonly ChatMessage[] Go = [new(ChatRole.User, "go")];

    private static Profile DeepSeekProfile() => new(Model: "deepseek-flash", Endpoint: DeepSeek);

    private static ChatCompletionsClient Client(ResponsesHandler handler, Profile? profile = null, ISet<string>? sessionCallIds = null) =>
        new(new HttpClient(handler), profile ?? DeepSeekProfile(), initialBackoff: TimeSpan.Zero, sessionCallIds: sessionCallIds,
            disposeHttpClient: true);

    private static async Task<List<ChatResponseUpdate>> Collect(IChatClient client, IEnumerable<ChatMessage>? messages = null,
        ChatOptions? options = null)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(messages ?? Go, options)) updates.Add(update);
        return updates;
    }

    /// <summary>SSE text with one <c>data:</c> event per chunk (<c>[DONE]</c> is a chunk too).</summary>
    private static string Events(params string[] chunks)
    {
        var sse = new StringBuilder();
        foreach (string chunk in chunks) sse.Append("data: ").Append(chunk).Append("\n\n");
        return sse.ToString();
    }

    /// <summary>A complete stream: the chunks, then <c>[DONE]</c>.</summary>
    private static string Answer(params string[] chunks) => Events([.. chunks, "[DONE]"]);

    private static string Content(string text) => $$$"""{"choices":[{"delta":{"content":{{{JsonSerializer.Serialize(text, TestJson.Options)}}}}}]}""";

    private static string Text(IEnumerable<ChatResponseUpdate> updates) =>
        string.Concat(updates.SelectMany(u => u.Contents.OfType<TextContent>()).Select(t => t.Text));

    private static List<FunctionCallContent> Calls(IEnumerable<ChatResponseUpdate> updates) =>
        updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).ToList();

    // ---- Origin ----

    [Theory]
    [InlineData("https://custom-one.example/v1", "custom")]
    [InlineData(DeepSeek, "deepseek")]
    public async Task Origin_StampsEveryUpdateAndTheAggregatedMessage_WithoutChangingTheProviderClassification(string endpoint,
        string provider)
    {
        var profile = new Profile(Model: "model", Endpoint: endpoint);

        async Task<string> StampOf(Profile p)
        {
            using var other = Client(ResponsesHandler.Streams(Answer(Content("answer"))), p);
            var updates = await Collect(other);
            Assert.All(updates, u => Assert.Equal(updates[0].AdditionalProperties![OriginKey], u.AdditionalProperties![OriginKey]));
            return (string)updates[0].AdditionalProperties![OriginKey]!;
        }

        using var client = Client(ResponsesHandler.Streams(Answer(Content("answer"))), profile);
        Assert.Equal(provider, client.Metadata.ProviderName);
        var response = await client.GetResponseAsync(Go);
        string stamp = await StampOf(profile);

        Assert.Equal(stamp, response.Messages[0].AdditionalProperties![OriginKey]);
        if (provider == "deepseek")
        {
            Assert.Equal("deepseek|model|chat-completions", stamp);
        }
        else
        {
            // Each custom endpoint is its own origin, whatever its trailing slash.
            Assert.NotEqual(stamp, await StampOf(profile with { Endpoint = "https://custom-two.example/v1" }));
            Assert.Equal(stamp, await StampOf(profile with { Endpoint = endpoint + "/" }));
        }
    }

    // ---- Stream ----

    [Theory]
    [InlineData("call_original_123", """{"a": 10,"b":20}""", true, true)]
    // An empty id and one the session already holds are replaced by a new unique id.
    [InlineData("", """{"a": 10,"b":20}""", false, true)]
    [InlineData("call_reused", """{"a": 10,"b":20}""", false, true)]
    // A trailing comma still parses; arguments that do not parse keep their raw text for the repair loop.
    [InlineData("call_comma", """{"a": 10, "b": 20,}""", true, true)]
    [InlineData("call_bad", """{"a": 10,""", true, false)]
    public async Task AC1_Streaming_TextReasoningAndToolCalls_AccumulatesAndSynthesizesIds(string id,
        string arguments, bool idKept, bool parses)
    {
        string Call(string json) => """{"choices":[{"delta":{"tool_calls":[""" + json + "]}}]}";
        int half = arguments.Length / 2;
        var handler = ResponsesHandler.Streams(Answer(
            """{"choices":[{"delta":{"reasoning_content":"Let me calculate"}}]}""",
            """{"choices":[{"delta":{"reasoning_content":" the sum."}}]}""",
            Content("The result "),
            Content("is: "),
            // The call's arguments arrive in fragments.
            Call($$$"""{"index":0,"id":{{{JsonSerializer.Serialize(id, TestJson.Options)}}},"type":"function","function":{"name":"Calculate","arguments":{{{JsonSerializer.Serialize(arguments[..half], TestJson.Options)}}}}}"""),
            Call($$$"""{"index":0,"function":{"arguments":{{{JsonSerializer.Serialize(arguments[half..], TestJson.Options)}}}}}""")));
        var sessionCallIds = new HashSet<string>(StringComparer.Ordinal) { "call_reused" };
        using var client = Client(handler, sessionCallIds: sessionCallIds);

        var updates = await Collect(client);

        Assert.Equal(["Let me calculate", " the sum."], updates.SelectMany(u => u.Contents.OfType<TextReasoningContent>()).Select(r => r.Text));
        Assert.Equal(["The result ", "is: "], updates.SelectMany(u => u.Contents.OfType<TextContent>()).Select(t => t.Text));

        // The call only once the stream ended, as one complete FunctionCallContent.
        var call = Assert.IsType<FunctionCallContent>(Assert.Single(updates[^1].Contents));
        Assert.Single(Calls(updates));
        Assert.Equal("Calculate", call.Name);
        if (idKept)
        {
            Assert.Equal(id, call.CallId);
        }
        else
        {
            Assert.NotEqual(id, call.CallId);
            Assert.StartsWith("call_", call.CallId);
            Assert.True(call.CallId.Length > 10, call.CallId);
        }

        Assert.Contains(call.CallId, sessionCallIds);
        Assert.Contains("call_reused", sessionCallIds);

        if (parses)
        {
            Assert.Null(call.Exception);
            Assert.Equal(10, ((JsonElement)call.Arguments!["a"]!).GetInt32());
            Assert.Equal(20, ((JsonElement)call.Arguments!["b"]!).GetInt32());
        }
        else
        {
            Assert.Null(call.Arguments);
            Assert.IsAssignableFrom<JsonException>(call.Exception);
            Assert.Equal(arguments, call.RawRepresentation);
        }

        // One message id and the origin on every update of the attempt.
        Assert.False(string.IsNullOrEmpty(updates[0].MessageId));
        Assert.All(updates, u => Assert.Equal(updates[0].MessageId, u.MessageId));
        Assert.All(updates, u => Assert.Equal("deepseek|deepseek-flash|chat-completions", u.AdditionalProperties![OriginKey]));
    }

    [Theory]
    // Complete: [DONE], or a finish reason (at the choice or the delta) followed by EOF, a malformed chunk or a dropped connection.
    [InlineData("done", false, "", "Hello", 0)]
    [InlineData("done_only", false, "", "", 0)]
    [InlineData("data_after_done", false, "", "A", 0)]
    [InlineData("tool_calls_then_eof", false, "tool_calls", "Calling tool", 1)]
    [InlineData("vendor_reason_then_eof", false, "some_vendor_reason", "Calling tool", 1)]
    [InlineData("choice_finish_without_delta", false, "stop", "Done", 0)]
    [InlineData("delta_finish", false, "stop", "Done", 0)]
    [InlineData("malformed_after_finish", false, "stop", "Done", 0)]
    [InlineData("delta_finish", true, "stop", "Done", 0)]
    [InlineData("tool_calls_then_eof", true, "tool_calls", "Calling tool", 1)]
    // Fails the turn, keeping what streamed and emitting no call: no terminal signal, a bad chunk, a server error.
    [InlineData("eof_after_content", false, "fail", "Partial answer", 0)]
    [InlineData("eof_with_tool_deltas", false, "fail", "", 0)]
    [InlineData("empty", false, "fail", "", 0)]
    [InlineData("empty_choices", false, "fail", "", 0)]
    [InlineData("empty_finish_reason", false, "fail", "x", 0)]
    [InlineData("ping", false, "fail", "", 0)]
    [InlineData("eof_after_content", true, "fail:io", "Partial answer", 0)]
    [InlineData("""{"id":"c","function":{"name":"Read","arguments":"{}"}}""", false, "fail:index", "Hi", 0)]
    [InlineData("""{"index":"0","id":"c","function":{"name":"Read","arguments":"{}"}}""", false, "fail:index", "Hi", 0)]
    [InlineData("""{"index":-1,"id":"c","function":{"name":"Read","arguments":"{}"}}""", false, "fail:index", "Hi", 0)]
    [InlineData("""{"index":1.5,"id":"c","function":{"name":"Read","arguments":"{}"}}""", false, "fail:index", "Hi", 0)]
    [InlineData("malformed_first", false, "fail:json", "", 0)]
    [InlineData("malformed_mid", false, "fail:json", "Hello", 0)]
    [InlineData("malformed_with_tool_deltas", false, "fail:json", "", 0)]
    [InlineData("error_payload", false, "fail", "", 0)]
    [InlineData("error_event", false, "fail", "", 0)]
    [InlineData("plain_error_event", false, "fail:plain error", "", 0)]
    public async Task Streaming_EndsCleanlyOnItsTerminalSignal_AndOtherwiseFailsTheTurn_WithoutARetry(string kind, bool drop,
        string outcome, string text, int calls)
    {
        const string call = """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_fr","function":{"name":"Read","arguments":"{\"path\":\"a.txt\"}"}}]}}]}""";
        string Finish(string reason) => $$"""{"choices":[{"delta":{},"finish_reason":"{{reason}}"}]}""";
        string body = kind switch
        {
            "done" => Answer(Content("Hello")),
            "done_only" => Answer(),
            // A chunk after [DONE] is never read, so its invalid index fails nothing.
            "data_after_done" => Answer(Content("A")) + Events("""{"choices":[{"delta":{"tool_calls":[{"index":-1,"id":"c"}]}}]}"""),
            "tool_calls_then_eof" => Events(Content("Calling tool"), call, Finish("tool_calls")),
            "vendor_reason_then_eof" => Events(Content("Calling tool"), call, Finish("some_vendor_reason")),
            "choice_finish_without_delta" => Events(Content("Done"), """{"choices":[{"finish_reason":"stop"}]}"""),
            "delta_finish" => Events("""{"choices":[{"delta":{"content":"Done","finish_reason":"stop"}}]}"""),
            "malformed_after_finish" => Answer("""{"choices":[{"delta":{"content":"Done"},"finish_reason":"stop"}]}""", "{malformed}"),
            "eof_after_content" => Events(Content("Partial "), Content("answer")),
            "eof_with_tool_deltas" => Events(
                """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"Read","arguments":"{\"path\":"}}]}}]}"""),
            "empty" => string.Empty,
            "empty_choices" => Events("""{"choices":[]}"""),
            "empty_finish_reason" => Events("""{"choices":[{"delta":{"content":"x"},"finish_reason":""}]}"""),
            "ping" => ": ping\n\n",
            "malformed_first" => Events("{not json"),
            "malformed_mid" => Answer(Content("Hello"), "{corrupted}"),
            "malformed_with_tool_deltas" => Answer(call, "{bad json}"),
            "error_payload" => Answer("""{"error":{"message":"Rate limit exceeded","type":"requests"}}"""),
            "error_event" => "event: error\ndata: {\"message\":\"Internal cluster error\"}\n\n",
            "plain_error_event" => "event: error\ndata: plain error\n\n",
            // Anything else is a tool-call delta with an invalid index, after some text and before the finish reason.
            _ => Answer(Content("Hi"), """{"choices":[{"delta":{"tool_calls":[""" + kind + "]}}]}", Finish("tool_calls"))
        };
        var handler = new ResponsesHandler(() => drop ? ResponsesHandler.Sse(new PartStream(body, null)) : ResponsesHandler.Sse(body));
        using var client = Client(handler);
        var seen = new List<ChatResponseUpdate>();

        async Task Read()
        {
            await foreach (var update in client.GetStreamingResponseAsync(Go)) seen.Add(update);
        }

        if (outcome.StartsWith("fail", StringComparison.Ordinal))
        {
            var ex = await Assert.ThrowsAsync<TurnFailureException>(Read);
            switch (outcome)
            {
                case "fail:io":
                    Assert.IsType<IOException>(ex.InnerException);
                    break;
                case "fail:index":
                    Assert.IsType<InvalidDataException>(ex.InnerException);
                    break;
                case "fail:json":
                    Assert.IsAssignableFrom<JsonException>(ex.InnerException);
                    break;
                case "fail:plain error":
                    Assert.Equal("SSE stream error event received: plain error", ex.Message);
                    break;
            }

            Assert.DoesNotContain(seen, u => u.FinishReason != null);
        }
        else
        {
            await Read();
            string[] expected = outcome.Length == 0 ? [] : [outcome];
            Assert.Equal(expected, seen.Where(u => u.FinishReason != null).Select(u => u.FinishReason!.Value.Value));
        }

        Assert.Equal(text, Text(seen));
        Assert.Equal(calls, Calls(seen).Count);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(null, "full")]
    [InlineData(null, "bare")]
    [InlineData(null, "none")]
    [InlineData(true, "full")]
    // streamUsage: false (a bool or its text) stops the client asking for usage.
    [InlineData(false, "none")]
    [InlineData("false", "none")]
    public async Task Usage_IsAskedFor_AndComesAsOneFinalUpdate_OrAsTheAggregatedResponsesUsage(object? streamUsage, string usage)
    {
        string? usageChunk = usage switch
        {
            "full" => """{"choices":[],"usage":{"prompt_tokens":300,"completion_tokens":40,"total_tokens":340,"prompt_tokens_details":{"cached_tokens":256},"completion_tokens_details":{"reasoning_tokens":12}}}""",
            "bare" => """{"choices":[],"usage":{"prompt_tokens":300,"completion_tokens":40}}""",
            _ => null
        };
        string[] chunks =
        [
            Content("Reading"),
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_u1","type":"function","function":{"name":"Read","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""",
            .. usageChunk is null ? Array.Empty<string>() : [usageChunk]
        ];
        var extras = new Dictionary<string, JsonElement> { ["top_k"] = JsonValues.FromNumber(20) };
        if (streamUsage is bool flag) extras["streamUsage"] = JsonValues.FromBool(flag);
        else if (streamUsage is string text) extras["streamUsage"] = JsonValues.FromString(text);
        var handler = ResponsesHandler.Streams(Answer(chunks), Answer(chunks));
        using var client = Client(handler, DeepSeekProfile() with { Extras = extras });

        var updates = await Collect(client);
        var response = await client.GetResponseAsync(Go);

        var body = handler.Requests[0].Json();
        Assert.Equal(streamUsage is null or true, body.TryGetProperty("stream_options", out var streamOptions) &&
            streamOptions.GetProperty("include_usage").GetBoolean());
        // The client's own flag is never a wire field; other extras are.
        Assert.False(body.TryGetProperty("streamUsage", out _));
        Assert.Equal(20, body.GetProperty("top_k").GetInt32());

        Assert.DoesNotContain(response.Messages.SelectMany(m => m.Contents), c => c is UsageContent);
        if (usageChunk is null)
        {
            Assert.DoesNotContain(updates, u => u.Contents.OfType<UsageContent>().Any());
            Assert.Null(response.Usage);
            return;
        }

        // One usage update, the last, after the calls, in the same attempt.
        var details = Assert.IsType<UsageContent>(Assert.Single(updates[^1].Contents)).Details;
        Assert.Single(updates, u => u.Contents.OfType<UsageContent>().Any());
        Assert.True(updates.FindIndex(u => u.Contents.OfType<FunctionCallContent>().Any()) < updates.Count - 1);
        Assert.Equal(updates[0].MessageId, updates[^1].MessageId);
        Assert.Equal(updates[0].AdditionalProperties![OriginKey], updates[^1].AdditionalProperties![OriginKey]);

        Assert.Equal(300, details.InputTokenCount);
        Assert.Equal(40, details.OutputTokenCount);
        // Counts the provider leaves out stay null.
        Assert.Equal(usage == "full" ? 340 : null, details.TotalTokenCount);
        Assert.Equal(usage == "full" ? 256 : null, details.CachedInputTokenCount);
        Assert.Equal(usage == "full" ? 12 : null, details.ReasoningTokenCount);
        Assert.Equal(300, response.Usage?.InputTokenCount);
        Assert.Equal(details.CachedInputTokenCount, response.Usage?.CachedInputTokenCount);
    }

    // ---- Reasoning replay (AD-3) ----

    [Theory]
    [InlineData("deepseek|deepseek-flash|chat-completions", true)]
    [InlineData("openai|o1-preview|chat-completions", false)]
    [InlineData("deepseek|deepseek-flash|responses", false)]
    // A message with no origin stamp keeps its reasoning.
    [InlineData(null, true)]
    public async Task Replay_ReasoningGoesBackVerbatimToTheSameModelAndProtocol_AndIsStrippedForAnyOther(string? origin, bool sent)
    {
        var assistant = new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("Thinking about simple arithmetic... step 1: 2+2 = 4."),
            new TextContent("The answer is 4.")
        ]);
        if (origin is not null) assistant.AdditionalProperties = new AdditionalPropertiesDictionary { [OriginKey] = origin };
        var handler = ResponsesHandler.Streams(Answer(Content("ok")));
        using var client = Client(handler);

        await Collect(client, [new(ChatRole.User, "What is 2+2?"), assistant, new(ChatRole.User, "Now multiply by 3.")]);

        var messages = handler.Requests[0].Json().GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());
        var sentAssistant = messages[1];
        Assert.Equal("assistant", sentAssistant.GetProperty("role").GetString());
        Assert.Equal("The answer is 4.", sentAssistant.GetProperty("content").GetString());
        Assert.Equal(sent, sentAssistant.TryGetProperty("reasoning_content", out var reasoning));
        if (sent) Assert.Equal("Thinking about simple arithmetic... step 1: 2+2 = 4.", reasoning.GetString());
    }

    // ---- Request ----

    [Fact]
    public async Task AC5_ProfileExtrasAndEffort_AppearOnWire_AndProvenanceStamped()
    {
        var profile = new Profile(
            Model: "mistral-5-flash",
            Endpoint: "https://api.mistral.ai/openai/v1",
            Protocol: "chat-completions",
            Effort: "high",
            Extras: new Dictionary<string, JsonElement>
            {
                ["top_k"] = JsonValues.FromNumber(20),
                ["preserve_thinking"] = JsonValues.FromBool(true),
                ["parallel_tool_calls"] = JsonValues.FromBool(false),
                ["sessionAffinity"] = JsonValues.FromString("cluster-pod-1234")
            });
        var handler = ResponsesHandler.Streams(Answer(Content("Profile options tested")));
        using var client = Client(handler, profile);

        var update = Assert.Single(await Collect(client));

        var request = handler.Requests[0];
        var body = request.Json();
        Assert.Equal("high", body.GetProperty("reasoning_effort").GetString());
        Assert.Equal(20, body.GetProperty("top_k").GetInt32());
        Assert.True(body.GetProperty("preserve_thinking").GetBoolean());
        Assert.False(body.GetProperty("parallel_tool_calls").GetBoolean());

        // The affinity goes as a header, never in the body.
        Assert.Equal("cluster-pod-1234",
            request.Headers.TryGetValue("session-affinity", out string? affinity) ? affinity : request.Headers["x-session-affinity"]);
        Assert.False(body.TryGetProperty("sessionAffinity", out _));

        Assert.Equal("mistral|mistral-5-flash|chat-completions", update.AdditionalProperties![OriginKey]);
    }

    [Theory]
    [InlineData("20", "20")]
    [InlineData("20.0", "20")]
    [InlineData("1e2", "100")]
    [InlineData("20.5", "20.5")]
    [InlineData("\"20\"", "20")]
    [InlineData("\"20.0\"", "20")]
    [InlineData("\"20.5\"", "20.5")]
    [InlineData("\"NaN\"", null)]
    [InlineData("\"Infinity\"", null)]
    [InlineData("\"20,5\"", null)]
    [InlineData("\"not-a-number\"", null)]
    public async Task TopKExtra_NormalizesWholeFloatingNumbersToIntegerTokens_AndParsesStringsInvariantly(string rawExtraJson, string? expectedWireToken)
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // Verify string parsing is intentionally invariant even under a comma-decimal culture.
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            var profile = DeepSeekProfile() with
            {
                Extras = new Dictionary<string, JsonElement>
                {
                    ["top_k"] = JsonElement.Parse(rawExtraJson)
                }
            };
            var handler = ResponsesHandler.Streams(Answer(Content("ok")));
            using var client = Client(handler, profile);

            await Collect(client);

            var body = handler.Requests[0].Json();
            if (expectedWireToken is null)
            {
                Assert.False(body.TryGetProperty("top_k", out _));
            }
            else
            {
                var topK = body.GetProperty("top_k");
                Assert.Equal(JsonValueKind.Number, topK.ValueKind);
                Assert.Equal(expectedWireToken, topK.GetRawText());
                if (!expectedWireToken.Contains('.'))
                {
                    Assert.Equal(long.Parse(expectedWireToken, System.Globalization.CultureInfo.InvariantCulture), topK.GetInt64());
                }
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public async Task ToolResultAndCallArgument_OfATypeWithNoJsonForm_ThrowNotSupportedException()
    {
        var handler = ResponsesHandler.Streams(Answer(Content("Final answer")));
        using var client = Client(handler);

        await Assert.ThrowsAsync<NotSupportedException>(() => Collect(client,
        [
            new(ChatRole.User, "Do tasks"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["custom"] = new TestJson.Opaque() })])
        ]));

        await Assert.ThrowsAsync<NotSupportedException>(() => Collect(client,
        [
            new(ChatRole.User, "Do tasks"),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", new TestJson.Opaque())])
        ]));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MultiTurn_AssistantToolCallsAndToolResults_SerializedCorrectlyOnWire()
    {
        var transcript = new List<ChatMessage>
        {
            new(ChatRole.User, "Do tasks"),
            new(ChatRole.Assistant,
            [
                new TextReasoningContent("Need to call tools"),
                new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["path"] = "file.cs" }),
                // Empty raw arguments go as "{}".
                new FunctionCallContent("call_2", "NoArgs") { RawRepresentation = "" }
            ])
            {
                AdditionalProperties = new AdditionalPropertiesDictionary { [OriginKey] = "deepseek|deepseek-flash|chat-completions" }
            },
            new(ChatRole.Tool,
            [
                new FunctionResultContent("call_1", "class Sample {}"),
                new FunctionResultContent("call_2", new Dictionary<string, object?> { ["status"] = "ok", ["count"] = 42 })
            ]),
            new(new ChatRole("custom-role"), "Custom role text"),
            new(ChatRole.User, "Continue")
        };
        var read = AIFunctionFactory.Create((string file_path) => "file content", "Read", "Reads a file");
        var options = new ChatOptions
        {
            Tools = [read],
            ToolMode = ChatToolMode.RequireSpecific("Read"),
            MaxOutputTokens = 500,
            StopSequences = ["STOP", "END"]
        };
        var handler = ResponsesHandler.Streams(Answer(Content("Final answer")));
        using var client = Client(handler);

        await Collect(client, transcript, options);

        var body = handler.Requests[0].Json();
        var messages = body.GetProperty("messages");
        Assert.Equal(["user", "assistant", "tool", "tool", "custom-role", "user"],
            messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));

        // "content": null stays when the message has tool calls.
        var assistant = messages[1];
        Assert.Equal(JsonValueKind.Null, assistant.GetProperty("content").ValueKind);
        Assert.Equal("Need to call tools", assistant.GetProperty("reasoning_content").GetString());
        var calls = assistant.GetProperty("tool_calls");
        Assert.Equal(["call_1", "call_2"], calls.EnumerateArray().Select(c => c.GetProperty("id").GetString()));
        Assert.All(calls.EnumerateArray(), c => Assert.Equal("function", c.GetProperty("type").GetString()));
        Assert.Equal("{\"path\":\"file.cs\"}", calls[0].GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal("{}", calls[1].GetProperty("function").GetProperty("arguments").GetString());

        Assert.Equal("call_1", messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("class Sample {}", messages[2].GetProperty("content").GetString());
        Assert.Equal("call_2", messages[3].GetProperty("tool_call_id").GetString());
        // A result that is not text goes as its JSON.
        Assert.Equal("""{"status":"ok","count":42}""", messages[3].GetProperty("content").GetString());

        Assert.Equal("Custom role text", messages[4].GetProperty("content").GetString());

        var tool = Assert.Single(body.GetProperty("tools").EnumerateArray());
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal("Read", tool.GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("Reads a file", tool.GetProperty("function").GetProperty("description").GetString());
        Assert.True(JsonElement.DeepEquals(read.JsonSchema, tool.GetProperty("function").GetProperty("parameters")));
        Assert.Equal("""{"type":"function","function":{"name":"Read"}}""", body.GetProperty("tool_choice").GetRawText());
        Assert.Equal(500, body.GetProperty("max_tokens").GetInt32());
        Assert.Equal("""["STOP","END"]""", body.GetProperty("stop").GetRawText());
    }

    [Theory]
    [InlineData(DeepSeek, null, "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://api.deepseek.com/v1/", null, "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://api.moonshot.cn/v1/chat/completions/", null, "https://api.moonshot.cn/v1/chat/completions")]
    // A profile without an endpoint posts to the transport's base address, keeping its path.
    [InlineData(null, "http://localhost:5000/v1", "http://localhost:5000/v1/chat/completions")]
    [InlineData(null, "https://gw.example/v1/?api-version=1", "https://gw.example/v1/chat/completions?api-version=1")]
    [InlineData("v1/?api-version=1", "https://gw.example/base/", "https://gw.example/base/v1/chat/completions?api-version=1")]
    [InlineData("chat/completions?api-version=1", "https://gw.example/base/", "https://gw.example/base/chat/completions?api-version=1")]
    public async Task Request_Url_IsTheEndpointPlusChatCompletions_UnlessItAlreadyEndsSo(string? endpoint, string? baseAddress,
        string expected)
    {
        var handler = ResponsesHandler.Streams(Answer(Content("ok")));
        var http = new HttpClient(handler);
        if (baseAddress is not null) http.BaseAddress = new Uri(baseAddress);
        using var client = new ChatCompletionsClient(http, new Profile(Model: "m", Endpoint: endpoint),
            disposeHttpClient: true);

        await Collect(client);

        Assert.Equal(expected, handler.Requests[0].Uri.AbsoluteUri);
    }

    // ---- Retry ----

    [Theory]
    [InlineData(new[] { 429, 503 }, true)]
    [InlineData(new[] { 500, 500, 500, 500 }, false)]
    [InlineData(new[] { 400 }, false)]
    public async Task Retry_TransientStatus_IsRetriedBeforeTheFirstEvent_AndAFailureKeepsItsStatusAndABodyExcerpt(int[] statuses,
        bool succeeds)
    {
        string errorBody = """{"error":{"message":"Extra inputs are not permitted, field: 'preserve_thinking'"}}""" +
            new string(' ', 10) + new string('z', 2000);
        var responses = statuses.Select<int, Func<HttpResponseMessage>>(s => () => ResponsesHandler.Status(s, errorBody)).ToList();
        if (succeeds) responses.Add(() => ResponsesHandler.Sse(Answer(Content("Success after retries"))));
        var handler = new ResponsesHandler([.. responses]);
        using var client = Client(handler);

        if (succeeds)
        {
            Assert.Equal("Success after retries", Text(await Collect(client)));
        }
        else
        {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

            Assert.Equal((HttpStatusCode)statuses[^1], ex.StatusCode);
            Assert.Contains(statuses[^1].ToString(), ex.Message);
            Assert.Contains(errorBody[..1000].Trim(), ex.Message);
            Assert.DoesNotContain(errorBody[..1001], ex.Message);
        }

        // 3 retries by default, and none for a status that is not transient.
        Assert.Equal(responses.Count, handler.Requests.Count);
    }
}
