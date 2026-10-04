using System.Diagnostics;
using System.Net;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Providers;

/// <summary>
/// The Responses protocol client (Story 14.2) against recorded streams: what it sends, what each stream event becomes,
/// when it retries, how encrypted reasoning travels, and that no token reaches an exception message.
/// </summary>
public sealed class ResponsesClientTests
{
    private const string Token = "fixture-access-token-0123456789";
    private const string ApiKey = "sk-fixture-api-key-0123456789";
    private const string OriginKey = "cn.origin";

    private static readonly ChatMessage[] Go = [new(ChatRole.User, "go")];

    private static Profile ChatGptProfile(string? endpoint = null, string? effort = "medium",
        Dictionary<string, object?>? extras = null, SamplingSettings? sampling = null, string model = "gpt-fixture",
        string protocol = "responses") =>
        new(ModelId: model, Provider: new ProviderSettings(endpoint, Auth: ProviderSettings.ChatGptAuth), Protocol: protocol,
            ReasoningEffort: effort, Sampling: sampling, Extras: extras);

    private static Profile ApiKeyProfile(string? endpoint = "https://api.example.com/v1", Dictionary<string, object?>? extras = null) =>
        new(ModelId: "gpt-fixture", Provider: new ProviderSettings(endpoint, ApiKey), Protocol: "responses", Extras: extras);

    /// <summary>A sign-in that hands out <c>Token</c>, <c>Token-2</c>, … and counts how often it is asked.</summary>
    private sealed class FakeSignIn(string? accountId = "acct-fixture")
    {
        public int Calls { get; private set; }

        public List<string> Tokens { get; } = [];

        public Task<ChatGptAccess> GetAccessAsync(CancellationToken cancellationToken)
        {
            Calls++;
            string token = Calls == 1 ? Token : $"{Token}-{Calls}";
            Tokens.Add(token);
            return Task.FromResult(new ChatGptAccess(token, accountId, ChatGptSource.CodeNinja));
        }
    }

    private static ResponsesClient Client(ResponsesHandler handler, Profile? profile = null, FakeSignIn? signIn = null,
        int maxRetries = 3, TimeSpan? initialBackoff = null, ISet<string>? sessionCallIds = null)
    {
        profile ??= ChatGptProfile();
        return new ResponsesClient(new HttpClient(handler), profile, (signIn ?? new FakeSignIn()).GetAccessAsync, maxRetries,
            initialBackoff ?? TimeSpan.Zero, sessionCallIds, disposeHttpClient: true);
    }

    private static async Task<List<ChatResponseUpdate>> Collect(ResponsesClient client, IEnumerable<ChatMessage>? messages = null,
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

    private static IEnumerable<string> Keys(JsonElement element) => element.EnumerateObject().Select(p => p.Name);

    private static AIFunction ReadTool() => AIFunctionFactory.Create((string file_path) => "contents", "Read", "Reads a file");

    private static ChatMessage Assistant(string origin, params AIContent[] contents) => new(ChatRole.Assistant, contents)
    {
        AdditionalProperties = new AdditionalPropertiesDictionary { [OriginKey] = origin }
    };

    // ---- Request: URL, headers, body ----

    [Fact]
    public async Task Request_ChatGptProfile_PostsToTheSubscriptionEndpoint_WithSignInHeadersAndCodexBody()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, [new(ChatRole.System, "You are CodeNinja."), new(ChatRole.User, "read a.txt")],
            new ChatOptions { Tools = [ReadTool()] });

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://chatgpt.com/backend-api/codex/responses", request.Uri.AbsoluteUri);
        Assert.Equal(request.Uri, client.RequestUri);
        Assert.Equal("text/event-stream", request.Headers["Accept"]);
        Assert.Equal("Bearer " + Token, request.Headers["Authorization"]);
        Assert.Equal("acct-fixture", request.Headers["ChatGPT-Account-ID"]);
        Assert.Equal("codex_cli_rs", request.Headers["originator"]);
        Assert.Equal(ChatGptOAuth.Originator, request.Headers["originator"]);
        Assert.Matches(@"^codeninja/\d+\.\d+\.\d+", request.Headers["User-Agent"]);
        Assert.True(Guid.TryParse(client.SessionId, out _));
        Assert.Equal(client.SessionId, request.Headers["session-id"]);

        var body = request.Json();
        Assert.Equal(
            ["model", "stream", "instructions", "input", "tools", "tool_choice", "parallel_tool_calls", "reasoning", "store",
                "include", "prompt_cache_key"],
            Keys(body));
        Assert.Equal("gpt-fixture", body.GetProperty("model").GetString());
        Assert.True(body.GetProperty("stream").GetBoolean());
        Assert.Equal("You are CodeNinja.", body.GetProperty("instructions").GetString());
        Assert.Equal("auto", body.GetProperty("tool_choice").GetString());
        Assert.True(body.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.Equal("""{"effort":"medium","summary":"auto"}""", body.GetProperty("reasoning").GetRawText());
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.Equal("""["reasoning.encrypted_content"]""", body.GetProperty("include").GetRawText());
        Assert.Equal(client.SessionId, body.GetProperty("prompt_cache_key").GetString());

        var tool = Assert.Single(body.GetProperty("tools").EnumerateArray());
        Assert.Equal(["type", "name", "description", "strict", "parameters"], Keys(tool));
        Assert.Equal("function", tool.GetProperty("type").GetString());
        Assert.Equal("Read", tool.GetProperty("name").GetString());
        Assert.Equal("Reads a file", tool.GetProperty("description").GetString());
        Assert.False(tool.GetProperty("strict").GetBoolean());
        Assert.True(JsonElement.DeepEquals(ReadTool().JsonSchema, tool.GetProperty("parameters")));

        var input = Assert.Single(body.GetProperty("input").EnumerateArray());
        Assert.Equal("""{"type":"message","role":"user","content":[{"type":"input_text","text":"read a.txt"}]}""", input.GetRawText());
    }

    [Fact]
    public async Task Request_NoToolsSamplingOrEffort_LeavesTheOptionalFieldsOut()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler, ChatGptProfile(effort: null));

        await Collect(client);

        var body = handler.Requests[0].Json();
        Assert.Equal(
            ["model", "stream", "instructions", "input", "tool_choice", "parallel_tool_calls", "reasoning", "store", "include",
                "prompt_cache_key"],
            Keys(body));
        Assert.Equal("""{"summary":"auto"}""", body.GetProperty("reasoning").GetRawText());
        Assert.Equal(string.Empty, body.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task Request_SamplingAndOptions_SendTemperatureTopPAndMaxOutputTokens_OptionsWin()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"), ResponsesFixtures.Read("answer"));
        using var client = Client(handler, ChatGptProfile(sampling: new SamplingSettings(Temperature: 0.2, TopP: 0.9)));

        await Collect(client);
        await Collect(client, options: new ChatOptions { Temperature = 0.7f, TopP = 0.5f, MaxOutputTokens = 256 });

        var fromProfile = handler.Requests[0].Json();
        Assert.Equal(0.2, fromProfile.GetProperty("temperature").GetDouble());
        Assert.Equal(0.9, fromProfile.GetProperty("top_p").GetDouble());
        Assert.False(fromProfile.TryGetProperty("max_output_tokens", out _));

        var fromOptions = handler.Requests[1].Json();
        Assert.Equal(0.7, fromOptions.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(0.5, fromOptions.GetProperty("top_p").GetDouble(), 3);
        Assert.Equal(256, fromOptions.GetProperty("max_output_tokens").GetInt32());
    }

    [Theory]
    [InlineData(null, true, "https://chatgpt.com/backend-api/codex/responses")]
    [InlineData(null, false, "https://api.openai.com/v1/responses")]
    [InlineData("https://proxy.example.com/v1", true, "https://proxy.example.com/v1/responses")]
    [InlineData("https://proxy.example.com/v1/", false, "https://proxy.example.com/v1/responses")]
    [InlineData("https://proxy.example.com/v1/responses", true, "https://proxy.example.com/v1/responses")]
    [InlineData("https://proxy.example.com/v1/Responses/", false, "https://proxy.example.com/v1/Responses")]
    public async Task Request_Url_IsTheEndpointPlusResponses_OrTheDefaultForTheAuth(string? endpoint, bool chatGpt, string expected)
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler, chatGpt ? ChatGptProfile(endpoint) : ApiKeyProfile(endpoint));

        await Collect(client);

        Assert.Equal(expected, handler.Requests[0].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Request_ApiKeyProfile_SignsWithTheKey_SendsNoAccountHeader_AndNeverAsksTheSignIn()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        var signIn = new FakeSignIn();
        using var client = Client(handler, ApiKeyProfile(), signIn);

        await Collect(client);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.example.com/v1/responses", request.Uri.AbsoluteUri);
        Assert.Equal("Bearer " + ApiKey, request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey("ChatGPT-Account-ID"));
        Assert.Equal(0, signIn.Calls);
    }

    [Fact]
    public async Task Request_SignInWithoutAccountId_SendsNoAccountHeader()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler, signIn: new FakeSignIn(accountId: null));

        await Collect(client);

        Assert.Equal("Bearer " + Token, handler.Requests[0].Headers["Authorization"]);
        Assert.False(handler.Requests[0].Headers.ContainsKey("ChatGPT-Account-ID"));
    }

    [Fact]
    public async Task Request_HeaderExtras_AreAppliedLast_AndReplaceTheClientsOwnHeaders()
    {
        using var headers = JsonDocument.Parse("""{"User-Agent":"custom-agent/9","x-from-object":"o"}""");
        var extras = new Dictionary<string, object?>
        {
            ["header:originator"] = "my_originator",
            ["x-trace"] = "t-1",
            ["headers"] = headers.RootElement.Clone(),
            ["sessionAffinity"] = "sticky"
        };
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler, ChatGptProfile(extras: extras));

        await Collect(client);

        var request = handler.Requests[0];
        Assert.Equal("my_originator", request.Headers["originator"]);
        Assert.Equal("custom-agent/9", request.Headers["User-Agent"]);
        Assert.Equal("t-1", request.Headers["x-trace"]);
        Assert.Equal("o", request.Headers["x-from-object"]);
        Assert.Equal("sticky", request.Headers["session-affinity"]);
        Assert.Equal("sticky", request.Headers["x-session-affinity"]);

        // A header extra never becomes a body field.
        var body = request.Json();
        Assert.DoesNotContain(Keys(body), k => k is "header:originator" or "x-trace" or "headers" or "sessionAffinity");
    }

    [Fact]
    public async Task Request_BodyExtras_AreCopiedInLast_AndReplaceAFieldOfTheSameName()
    {
        var extras = new Dictionary<string, object?>
        {
            ["parallel_tool_calls"] = false,
            ["store"] = true,
            ["service_tier"] = "priority",
            ["streamUsage"] = false
        };
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler, ChatGptProfile(extras: extras));

        await Collect(client);

        var body = handler.Requests[0].Json();
        Assert.False(body.GetProperty("parallel_tool_calls").GetBoolean());
        Assert.True(body.GetProperty("store").GetBoolean());
        Assert.Equal("priority", body.GetProperty("service_tier").GetString());
        // The Chat Completions client's own flag is not a wire field of either protocol.
        Assert.False(body.TryGetProperty("streamUsage", out _));
    }

    [Fact]
    public async Task Request_Transcript_BecomesInstructionsAndInputItemsInOrder()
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
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, messages);

        var body = handler.Requests[0].Json();
        Assert.Equal("First system text.\n\nSecond system text.", body.GetProperty("instructions").GetString());
        string[] expected =
        [
            """{"type":"message","role":"user","content":[{"type":"input_text","text":"read it"}]}""",
            """{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Reading."}]}""",
            """{"type":"function_call","call_id":"call_1","name":"Read","arguments":"{\"file_path\":\"/p/a.txt\"}"}""",
            """{"type":"function_call_output","call_id":"call_1","output":"alpha"}""",
            """{"type":"function_call_output","call_id":"call_2","output":"{\"lines\":3}"}""",
            """{"type":"message","role":"developer","content":[{"type":"input_text","text":"A later system note."}]}""",
            """{"type":"message","role":"user","content":[{"type":"input_text","text":"thanks"}]}"""
        ];
        var input = body.GetProperty("input").EnumerateArray().ToList();
        Assert.Equal(expected.Length, input.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            using var item = JsonDocument.Parse(expected[i]);
            Assert.True(JsonElement.DeepEquals(item.RootElement, input[i]), $"input[{i}] is {input[i].GetRawText()}");
            // Same field order as the Codex request format, not only the same values.
            Assert.Equal(item.RootElement.EnumerateObject().Select(p => p.Name), input[i].EnumerateObject().Select(p => p.Name));
        }
    }

    [Theory]
    [InlineData("auto", "\"auto\"")]
    [InlineData("none", "\"none\"")]
    [InlineData("required", "\"required\"")]
    [InlineData("Read", """{"type":"function","name":"Read"}""")]
    public async Task Request_ToolChoice_FollowsTheToolMode(string mode, string expected)
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler);
        ChatToolMode toolMode = mode switch
        {
            "auto" => ChatToolMode.Auto,
            "none" => ChatToolMode.None,
            "required" => ChatToolMode.RequireAny,
            _ => ChatToolMode.RequireSpecific(mode)
        };

        await Collect(client, options: new ChatOptions { Tools = [ReadTool()], ToolMode = toolMode });

        Assert.Equal(expected, handler.Requests[0].Json().GetProperty("tool_choice").GetRawText());
    }

    // ---- Stream events ----

    [Fact]
    public async Task Stream_ToolCallResponse_StreamsReasoning_ThenEndsWithProtectedData_Calls_AndUsage()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("tool-loop-1"));
        using var client = Client(handler);

        var updates = await Collect(client);

        // The reasoning item's start is an empty reasoning update, so the loop's thinking timer starts before any text.
        var first = Assert.IsType<TextReasoningContent>(Assert.Single(updates[0].Contents));
        Assert.Equal(string.Empty, first.Text);
        Assert.Null(first.ProtectedData);

        // The second summary part is separated from the first by a blank line.
        Assert.Equal("The user wants both files. I will read a.txt first.\n\nThen b.txt.", ReasoningText(updates));
        Assert.Equal(string.Empty, Text(updates));

        // The finish reason, then exactly: protected reasoning, the complete calls, usage.
        int finish = updates.FindIndex(u => u.FinishReason != null);
        Assert.Equal(ChatFinishReason.ToolCalls, updates[finish].FinishReason);
        Assert.Empty(updates[finish].Contents);
        Assert.Equal(updates.Count - 4, finish);
        Assert.All(updates.Take(finish), u => Assert.All(u.Contents, c => Assert.Null(Assert.IsType<TextReasoningContent>(c).ProtectedData)));

        var reasoning = Assert.IsType<TextReasoningContent>(Assert.Single(updates[finish + 1].Contents));
        Assert.Equal(string.Empty, reasoning.Text);
        using (var items = JsonDocument.Parse(reasoning.ProtectedData!))
        {
            var item = Assert.Single(items.RootElement.EnumerateArray());
            Assert.True(JsonElement.DeepEquals(Assert.Single(ResponsesFixtures.ReasoningItems("tool-loop-1")), item));
            Assert.Equal("gAAAAAB-fixture-encrypted-reasoning-loop-1", item.GetProperty("encrypted_content").GetString());
        }

        var call = Assert.IsType<FunctionCallContent>(Assert.Single(updates[finish + 2].Contents));
        Assert.Equal("call_fixture_read_a", call.CallId);
        Assert.Equal("Read", call.Name);
        Assert.Equal("/project/a.txt", call.Arguments!["file_path"]?.ToString());
        Assert.Null(call.Exception);

        var usage = Assert.IsType<UsageContent>(Assert.Single(updates[finish + 3].Contents)).Details;
        Assert.Equal(1200, usage.InputTokenCount);
        Assert.Equal(0, usage.CachedInputTokenCount);
        Assert.Equal(48, usage.OutputTokenCount);
        Assert.Equal(32, usage.ReasoningTokenCount);
        Assert.Equal(1248, usage.TotalTokenCount);

        // One message id and the client's origin on every update of the attempt.
        Assert.StartsWith("msg_", updates[0].MessageId);
        Assert.All(updates, u => Assert.Equal(updates[0].MessageId, u.MessageId));
        Assert.All(updates, u => Assert.Equal("chatgpt|gpt-fixture|responses", u.AdditionalProperties![OriginKey]));
        Assert.All(updates, u => Assert.Equal(ChatRole.Assistant, u.Role));
    }

    [Fact]
    public async Task Stream_TextAndCall_StreamsTextDeltasOnce_AndKeepsTheCallForTheEnd()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("tool-loop-2"));
        using var client = Client(handler);

        var updates = await Collect(client);

        // The finished message item repeats the text; it is not emitted a second time.
        Assert.Equal(["Reading ", "b.txt next."], updates.SelectMany(u => u.Contents.OfType<TextContent>()).Select(t => t.Text));
        int lastText = updates.FindLastIndex(u => u.Contents.OfType<TextContent>().Any());
        int callUpdate = updates.FindIndex(u => u.Contents.OfType<FunctionCallContent>().Any());
        int finish = updates.FindIndex(u => u.FinishReason != null);
        Assert.True(lastText < finish && finish < callUpdate);
        Assert.Equal(ChatFinishReason.ToolCalls, updates[finish].FinishReason);
        Assert.Equal("call_fixture_read_b", Assert.Single(updates[callUpdate].Contents.OfType<FunctionCallContent>()).CallId);

        var usage = updates.SelectMany(u => u.Contents.OfType<UsageContent>()).Single().Details;
        Assert.Equal(1300, usage.InputTokenCount);
        Assert.Equal(1152, usage.CachedInputTokenCount);
        Assert.Equal(40, usage.OutputTokenCount);
        Assert.Equal(16, usage.ReasoningTokenCount);
        Assert.Equal(1340, usage.TotalTokenCount);
    }

    [Fact]
    public async Task Stream_SeveralReasoningItems_ArePackedIntoOneProtectedDataArray_AndFinishIsStop()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("tool-loop-3"));
        using var client = Client(handler);

        var updates = await Collect(client);

        Assert.Equal("a.txt says alpha and b.txt says beta.", Text(updates));
        Assert.Equal(ChatFinishReason.Stop, updates.Single(u => u.FinishReason != null).FinishReason);
        Assert.DoesNotContain(updates, u => u.Contents.OfType<FunctionCallContent>().Any());

        using var items = JsonDocument.Parse(ProtectedData(updates)!);
        var expected = ResponsesFixtures.ReasoningItems("tool-loop-3");
        Assert.Equal(2, expected.Count);
        Assert.Equal(2, items.RootElement.GetArrayLength());
        Assert.All(expected.Zip(items.RootElement.EnumerateArray()), pair => Assert.True(JsonElement.DeepEquals(pair.First, pair.Second)));
        Assert.IsType<UsageContent>(Assert.Single(updates[^1].Contents));
    }

    [Fact]
    public async Task Stream_NoReasoningItem_EmitsNoProtectedData()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler);

        var updates = await Collect(client);

        Assert.Equal("a.txt says alpha.", Text(updates));
        Assert.DoesNotContain(updates, u => u.Contents.OfType<TextReasoningContent>().Any());
    }

    [Fact]
    public async Task Stream_MessageItemWithoutDeltas_EmitsItsOutputText()
    {
        string stream = ResponsesFixtures.Events(
            ResponsesFixtures.Created,
            """{"type":"response.output_item.done","output_index":0,"item":{"id":"msg_1","type":"message","role":"assistant","content":[{"type":"output_text","text":"whole "},{"type":"refusal","refusal":"no"},{"type":"output_text","text":"answer"}]}}""",
            ResponsesFixtures.Completed());
        using var client = Client(ResponsesHandler.Streams(stream));

        var updates = await Collect(client);

        Assert.Equal("whole answer", Text(updates));
        Assert.Equal(ChatFinishReason.Stop, updates.Single(u => u.FinishReason != null).FinishReason);
    }

    [Fact]
    public async Task Stream_ReasoningTextDelta_IsAReasoningUpdate_AndUnknownEventsAreIgnored()
    {
        string stream = ResponsesFixtures.Events(
            ResponsesFixtures.Created,
            """{"type":"response.reasoning_text.delta","item_id":"rs_1","output_index":0,"content_index":0,"delta":"raw thought"}""",
            """{"type":"response.some_future_event","payload":{"delta":"ignored"}}""",
            """{"type":"response.output_text.delta","item_id":"msg_1","output_index":1,"delta":"hi"}""",
            ResponsesFixtures.Completed());
        using var client = Client(ResponsesHandler.Streams(stream));

        var updates = await Collect(client);

        Assert.Equal("raw thought", ReasoningText(updates));
        Assert.Equal("hi", Text(updates));
    }

    [Fact]
    public async Task Stream_IncompleteForMaxOutputTokens_EndsWithLength_AndKeepsTheUsage()
    {
        using var client = Client(ResponsesHandler.Streams(ResponsesFixtures.Read("incomplete")));

        var updates = await Collect(client);

        Assert.Equal("The answer starts but is cut", Text(updates));
        Assert.Equal(ChatFinishReason.Length, updates.Single(u => u.FinishReason != null).FinishReason);
        Assert.Equal(900, updates.SelectMany(u => u.Contents.OfType<UsageContent>()).Single().Details.InputTokenCount);
    }

    [Fact]
    public async Task Stream_IncompleteForContentFilter_EndsWithContentFilter()
    {
        string stream = ResponsesFixtures.Events(
            ResponsesFixtures.Created,
            """{"type":"response.incomplete","response":{"id":"resp_test","status":"incomplete","incomplete_details":{"reason":"content_filter"}}}""");
        using var client = Client(ResponsesHandler.Streams(stream));

        var updates = await Collect(client);

        Assert.Equal(ChatFinishReason.ContentFilter, updates.Single(u => u.FinishReason != null).FinishReason);
    }

    [Theory]
    [InlineData("""{"reason":"something_new"}""", "something_new")]
    [InlineData("null", "no reason given")]
    public async Task Stream_IncompleteForAnotherReason_FailsTheTurn(string details, string expected)
    {
        string stream = ResponsesFixtures.Events(
            ResponsesFixtures.Created,
            """{"type":"response.incomplete","response":{"id":"resp_test","status":"incomplete","incomplete_details":""" + details + "}}");
        var handler = ResponsesHandler.Streams(stream);
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.Contains(expected, ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Stream_ResponseFailed_FailsTheTurn_QuotingCodeAndMessage()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("failed"));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.Contains("context_length_exceeded", ex.Message);
        Assert.Contains("Your input exceeds the context window of this model.", ex.Message);
        // The failure came after the first event, so the request is not sent again.
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("""{"type":"error","code":"rate_limit_exceeded","message":"Slow down."}""")]
    [InlineData("""{"type":"error","error":{"code":"rate_limit_exceeded","message":"Slow down."}}""")]
    public async Task Stream_ErrorEvent_FailsTheTurn_QuotingCodeAndMessage(string error)
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Events(ResponsesFixtures.Created, error));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.Contains("rate_limit_exceeded: Slow down.", ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Stream_EndsWithoutATerminalEvent_FailsTheTurn_AfterStreamingWhatArrived()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("truncated"));
        using var client = Client(handler);
        var seen = new List<ChatResponseUpdate>();

        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Go)) seen.Add(update);
        });

        Assert.Contains("without a terminal event", ex.Message);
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
        string stream = ResponsesFixtures.Events(ResponsesFixtures.Created) + "event: response.output_text.delta\ndata: {\"type\":\n\n";
        var handler = ResponsesHandler.Streams(stream);
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.Contains("malformed JSON", ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Stream_MalformedCallArguments_KeepTheRawText_AndSetException()
    {
        using var client = Client(ResponsesHandler.Streams(ResponsesFixtures.Read("malformed-call")));

        var updates = await Collect(client);

        Assert.Equal(ChatFinishReason.ToolCalls, updates.Single(u => u.FinishReason != null).FinishReason);
        var call = updates.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).Single();
        Assert.Equal("call_fixture_malformed", call.CallId);
        Assert.Equal("Read", call.Name);
        Assert.Null(call.Arguments);
        Assert.IsType<JsonException>(call.Exception);
        Assert.Equal("{\"file_path\":\"/project/a.txt\"", call.RawRepresentation);
    }

    [Fact]
    public async Task Stream_CallIdAlreadyInTheSession_IsReplacedByANewUniqueId()
    {
        var sessionCallIds = new HashSet<string>(StringComparer.Ordinal) { "call_fixture_read_a" };
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("tool-loop-1"), ResponsesFixtures.Read("tool-loop-2"));
        using var client = Client(handler, sessionCallIds: sessionCallIds);
        Assert.Same(sessionCallIds, client.SessionCallIds);

        var reused = (await Collect(client)).SelectMany(u => u.Contents.OfType<FunctionCallContent>()).Single();
        var fresh = (await Collect(client)).SelectMany(u => u.Contents.OfType<FunctionCallContent>()).Single();

        Assert.NotEqual("call_fixture_read_a", reused.CallId);
        Assert.False(string.IsNullOrWhiteSpace(reused.CallId));
        Assert.Equal("call_fixture_read_b", fresh.CallId);
        Assert.Equal(3, sessionCallIds.Count);
        Assert.Contains(reused.CallId, sessionCallIds);
        Assert.Contains("call_fixture_read_b", sessionCallIds);
    }

    [Fact]
    public async Task Stream_CallWithoutAnId_GetsANonEmptyId()
    {
        string stream = ResponsesFixtures.Events(
            ResponsesFixtures.Created,
            """{"type":"response.output_item.done","output_index":0,"item":{"id":"fc_1","type":"function_call","name":"Read","arguments":"{}"}}""",
            """{"type":"response.output_item.done","output_index":1,"item":{"id":"fc_2","type":"function_call","call_id":"","name":"Read","arguments":"{}"}}""",
            ResponsesFixtures.Completed());
        using var client = Client(ResponsesHandler.Streams(stream));

        var calls = (await Collect(client)).SelectMany(u => u.Contents.OfType<FunctionCallContent>()).ToList();

        Assert.Equal(2, calls.Count);
        Assert.All(calls, c => Assert.False(string.IsNullOrWhiteSpace(c.CallId)));
        Assert.NotEqual(calls[0].CallId, calls[1].CallId);
    }

    [Fact]
    public async Task EachRequest_HasAFreshMessageId()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"), ResponsesFixtures.Read("answer"));
        using var client = Client(handler);

        var first = await Collect(client);
        var second = await Collect(client);

        Assert.False(string.IsNullOrEmpty(first[0].MessageId));
        Assert.NotEqual(first[0].MessageId, second[0].MessageId);
        // One prompt cache and one session id for the client, whatever the request.
        Assert.Equal(handler.Requests[0].Headers["session-id"], handler.Requests[1].Headers["session-id"]);
    }

    // ---- Retry ----

    [Fact]
    public async Task Retry_429WithRetryAfter_IsRetriedOnce_AfterThatWait_AndAsksTheSignInAgain()
    {
        var handler = new ResponsesHandler(
            () => ResponsesHandler.Status(429, """{"error":{"message":"rate limited"}}""", retryAfter: TimeSpan.Zero),
            () => ResponsesHandler.Sse(ResponsesFixtures.Read("answer")));
        var signIn = new FakeSignIn();
        // Without Retry-After the wait would be this backoff; the header's zero seconds must win.
        using var client = Client(handler, signIn: signIn, initialBackoff: TimeSpan.FromSeconds(60));

        var clock = Stopwatch.StartNew();
        var updates = await Collect(client);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"waited {clock.Elapsed}");
        Assert.Equal("a.txt says alpha.", Text(updates));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(2, signIn.Calls);
        Assert.Equal("Bearer " + signIn.Tokens[0], handler.Requests[0].Headers["Authorization"]);
        Assert.Equal("Bearer " + signIn.Tokens[1], handler.Requests[1].Headers["Authorization"]);
        Assert.NotEqual(signIn.Tokens[0], signIn.Tokens[1]);
        Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
        Assert.All(updates, u => Assert.Equal(updates[0].MessageId, u.MessageId));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task Retry_TransientStatusOnEveryAttempt_ThrowsWithStatusAndBodyExcerpt(int status)
    {
        var handler = new ResponsesHandler(Enumerable.Repeat<Func<HttpResponseMessage>>(
            () => ResponsesHandler.Status(status, """{"error":{"message":"upstream is down"}}"""), 3).ToArray());
        var signIn = new FakeSignIn();
        using var client = Client(handler, signIn: signIn, maxRetries: 2);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

        Assert.Equal((HttpStatusCode)status, ex.StatusCode);
        Assert.Contains($"HTTP {status}", ex.Message);
        Assert.Contains("upstream is down", ex.Message);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(3, signIn.Calls);
    }

    [Fact]
    public async Task Retry_NetworkError_IsRetried()
    {
        var handler = new ResponsesHandler(
            () => throw new HttpRequestException("Connection refused"),
            () => ResponsesHandler.Sse(ResponsesFixtures.Read("answer")));
        using var client = Client(handler);

        Assert.Equal("a.txt says alpha.", Text(await Collect(client)));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Retry_ConnectionDropBeforeTheFirstEvent_IsRetried()
    {
        var handler = new ResponsesHandler(
            () => ResponsesHandler.Sse(new PartStream([null])),
            () => ResponsesHandler.Sse(ResponsesFixtures.Read("answer")));
        using var client = Client(handler);

        Assert.Equal("a.txt says alpha.", Text(await Collect(client)));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task Retry_OtherStatus_IsNotRetried(int status)
    {
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(status, """{"error":{"message":"unsupported parameter"}}"""));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

        Assert.Equal((HttpStatusCode)status, ex.StatusCode);
        Assert.Contains("unsupported parameter", ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Retry_ConnectionDropAfterTheFirstEvent_IsNotRetried_AndFailsTheTurn()
    {
        var handler = new ResponsesHandler(
            () => ResponsesHandler.Sse(new PartStream(ResponsesFixtures.Events(ResponsesFixtures.Created), null)),
            () => ResponsesHandler.Sse(ResponsesFixtures.Read("answer")));
        var signIn = new FakeSignIn();
        using var client = Client(handler, signIn: signIn);

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.IsType<IOException>(ex.InnerException);
        Assert.Single(handler.Requests);
        Assert.Equal(1, signIn.Calls);
    }

    // ---- Sign-in ----

    [Fact]
    public async Task SignIn_NotSignedIn_FailsWithItsOwnMessage_SendsNothing_AndIsNotRetried()
    {
        var handler = new ResponsesHandler();
        int asked = 0;
        var failure = new ChatGptSignInException("not signed in to ChatGPT", "run codeninja login chatgpt");
        using var client = new ResponsesClient(new HttpClient(handler), ChatGptProfile(), _ =>
        {
            asked++;
            return Task.FromException<ChatGptAccess>(failure);
        }, initialBackoff: TimeSpan.Zero);

        var ex = await Assert.ThrowsAsync<ChatGptSignInException>(() => Collect(client));

        Assert.Same(failure, ex);
        Assert.Equal("not signed in to ChatGPT; run codeninja login chatgpt", ex.Message);
        Assert.Equal(1, asked);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SignIn_401OnAChatGptProfile_AddsTheLoginHint_AndIsNotRetried()
    {
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(401, """{"detail":"Unauthorized"}"""));
        using var client = Client(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Contains("HTTP 401", ex.Message);
        Assert.EndsWith("; run codeninja login chatgpt", ex.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task SignIn_401OnAnApiKeyProfile_HasNoLoginHint()
    {
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(401, """{"detail":"Unauthorized"}"""));
        using var client = Client(handler, ApiKeyProfile());

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

        Assert.Contains("HTTP 401", ex.Message);
        Assert.DoesNotContain("codeninja login", ex.Message);
    }

    [Fact]
    public void Constructor_ChatGptProfileWithoutASignIn_Throws()
    {
        using var http = new HttpClient(new ResponsesHandler());

        Assert.Throws<ArgumentException>(() => new ResponsesClient(http, ChatGptProfile(), access: null));
    }

    // ---- Secrets ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Secrets_ErrorBodyThatEchoesTheCredential_IsRedactedInTheException(bool chatGpt)
    {
        string secret = chatGpt ? Token : ApiKey;
        var handler = new ResponsesHandler(() => ResponsesHandler.Status(401, $"{{\"detail\":\"invalid token Bearer {secret}\"}}"));
        using var client = Client(handler, chatGpt ? ChatGptProfile() : ApiKeyProfile());

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Collect(client));

        Assert.DoesNotContain(secret, ex.ToString());
        Assert.Contains("[redacted]", ex.Message);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("error")]
    [InlineData("incomplete")]
    public async Task Secrets_StreamErrorThatEchoesTheToken_IsRedactedInTheException(string kind)
    {
        string terminal = kind switch
        {
            "failed" => $"{{\"type\":\"response.failed\",\"response\":{{\"error\":{{\"code\":\"bad_{Token}\",\"message\":\"token {Token} rejected\"}}}}}}",
            "error" => $"{{\"type\":\"error\",\"code\":\"bad\",\"message\":\"token {Token} rejected\"}}",
            _ => $"{{\"type\":\"response.incomplete\",\"response\":{{\"incomplete_details\":{{\"reason\":\"{Token}\"}}}}}}"
        };
        using var client = Client(ResponsesHandler.Streams(ResponsesFixtures.Events(ResponsesFixtures.Created, terminal)));

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.DoesNotContain(Token, ex.ToString());
        Assert.Contains("[redacted]", ex.Message);
    }

    [Fact]
    public async Task Secrets_NoUpdateCarriesTheToken()
    {
        using var client = Client(ResponsesHandler.Streams(ResponsesFixtures.Read("tool-loop-1")));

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
        Assert.DoesNotContain(Token, dump);
        Assert.DoesNotContain(Token, client.Metadata.ProviderUri?.ToString() ?? string.Empty);
    }

    // ---- Reasoning replay (AD-3) ----

    [Fact]
    public async Task Replay_OwnOrigin_SendsEachStoredReasoningItemUnchanged_BeforeTheMessagesOtherItems()
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("tool-loop-3"), ResponsesFixtures.Read("answer"));
        using var client = Client(handler);
        var first = await Collect(client);
        string protectedData = ProtectedData(first)!;

        var call = new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["file_path"] = "/p/a.txt" });
        ChatMessage[] messages =
        [
            new(ChatRole.User, "go"),
            Assistant(client.Origin,
                new TextReasoningContent("readable summary that is never sent") { ProtectedData = protectedData },
                new TextContent("Reading."), call),
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "alpha")]),
            new(ChatRole.User, "again")
        ];
        await Collect(client, messages);

        var request = handler.Requests[1];
        var input = request.Input();
        Assert.Equal(["message", "reasoning", "reasoning", "message", "function_call", "function_call_output", "message"],
            input.Select(i => i.GetProperty("type").GetString()));
        var expected = ResponsesFixtures.ReasoningItems("tool-loop-3");
        Assert.True(JsonElement.DeepEquals(expected[0], input[1]));
        Assert.True(JsonElement.DeepEquals(expected[1], input[2]));
        Assert.Equal("rs_fixture_loop_3a", input[1].GetProperty("id").GetString());
        Assert.Equal("gAAAAAB-fixture-encrypted-reasoning-loop-3b", input[2].GetProperty("encrypted_content").GetString());
        Assert.DoesNotContain("readable summary that is never sent", request.Body);
    }

    [Theory]
    [InlineData("chatgpt|gpt-fixture|responses", true)]
    [InlineData("ChatGPT|GPT-Fixture|Responses", true)]
    [InlineData("chatgpt|gpt-other|responses", false)]
    [InlineData("chatgpt|gpt-fixture|chat-completions", false)]
    [InlineData("openai|gpt-fixture|responses", false)]
    [InlineData(null, false)]
    public async Task Replay_ReasoningGoesBackOnlyToTheOriginThatProducedIt(string? origin, bool sent)
    {
        string protectedData = "[" + ResponsesFixtures.ReasoningItems("tool-loop-1")[0].GetRawText() + "]";
        var reasoning = new TextReasoningContent("readable thought") { ProtectedData = protectedData };
        var assistant = origin is null
            ? new ChatMessage(ChatRole.Assistant, [reasoning, new TextContent("answer")])
            : Assistant(origin, reasoning, new TextContent("answer"));
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, [new(ChatRole.User, "go"), assistant, new(ChatRole.User, "again")]);

        var request = handler.Requests[0];
        Assert.Equal(sent ? 1 : 0, request.Input("reasoning").Count);
        // "include" always names reasoning.encrypted_content; the encrypted data itself travels only inside input items.
        Assert.Equal(sent, request.Json().GetProperty("input").GetRawText().Contains("encrypted_content", StringComparison.Ordinal));
        Assert.DoesNotContain("readable thought", request.Body);
        // The message's text is sent either way.
        Assert.Contains(request.Input("message"), m => m.GetProperty("role").GetString() == "assistant");
    }

    [Fact]
    public async Task Replay_OriginRestoredFromASessionFile_IsStillRecognised()
    {
        string protectedData = "[" + ResponsesFixtures.ReasoningItems("tool-loop-1")[0].GetRawText() + "]";
        using var stamp = JsonDocument.Parse("\"chatgpt|gpt-fixture|responses\"");
        var assistant = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent(string.Empty) { ProtectedData = protectedData }])
        {
            AdditionalProperties = new AdditionalPropertiesDictionary { [OriginKey] = stamp.RootElement.Clone() }
        };
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler);

        await Collect(client, [new(ChatRole.User, "go"), assistant, new(ChatRole.User, "again")]);

        Assert.Single(handler.Requests[0].Input("reasoning"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"type\":\"reasoning\"}")]
    [InlineData("[1,\"text\",null]")]
    public async Task Replay_ProtectedDataThatIsNotAnItemArray_IsLeftOut(string protectedData)
    {
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler);
        var assistant = Assistant(client.Origin, new TextReasoningContent(string.Empty) { ProtectedData = protectedData }, new TextContent("answer"));

        await Collect(client, [new(ChatRole.User, "go"), assistant, new(ChatRole.User, "again")]);

        Assert.Equal(["message", "message", "message"], handler.Requests[0].Input().Select(i => i.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task Replay_RequestModelOverride_ChangesTheOrigin_SoReasoningOfTheProfileModelIsNotSent()
    {
        string protectedData = "[" + ResponsesFixtures.ReasoningItems("tool-loop-1")[0].GetRawText() + "]";
        var handler = ResponsesHandler.Streams(ResponsesFixtures.Read("answer"));
        using var client = Client(handler);
        var assistant = Assistant(client.Origin, new TextReasoningContent(string.Empty) { ProtectedData = protectedData }, new TextContent("answer"));

        var updates = await Collect(client, [new(ChatRole.User, "go"), assistant, new(ChatRole.User, "again")],
            new ChatOptions { ModelId = "gpt-override" });

        Assert.Equal("gpt-override", handler.Requests[0].Json().GetProperty("model").GetString());
        Assert.Empty(handler.Requests[0].Input("reasoning"));
        Assert.All(updates, u => Assert.Equal("chatgpt|gpt-override|responses", u.AdditionalProperties![OriginKey]));
    }

    // ---- Origin and metadata ----

    [Fact]
    public void Origin_IsProviderModelProtocol_SharedWithChatCompletions()
    {
        using var http = new HttpClient(new ResponsesHandler());
        var signIn = new FakeSignIn();

        var subscription = ChatGptProfile(protocol: "Responses");
        using var client = new ResponsesClient(http, subscription, signIn.GetAccessAsync);
        Assert.Equal("chatgpt|gpt-fixture|Responses", client.Origin);
        Assert.Equal(client.Origin, ChatCompletionsClient.OriginFor(subscription));
        Assert.Equal("chatgpt", client.Provider);
        Assert.Equal("chatgpt", client.Metadata.ProviderName);
        Assert.Equal("gpt-fixture", client.Metadata.DefaultModelId);
        Assert.Equal("gpt-fixture", client.ModelId);
        Assert.Equal("Responses", client.Protocol);

        // An endpoint on chatgpt.com is the same provider, whichever way the profile signs.
        var onHost = ApiKeyProfile("https://chatgpt.com/backend-api/codex");
        using var keyed = new ResponsesClient(http, onHost);
        Assert.Equal("chatgpt|gpt-fixture|responses", keyed.Origin);
        Assert.Equal(keyed.Origin, ChatCompletionsClient.OriginFor(onHost));

        var openAi = ApiKeyProfile(endpoint: null);
        using var defaulted = new ResponsesClient(http, openAi);
        Assert.Equal(defaulted.Origin, ChatCompletionsClient.OriginFor(openAi));

        using var official = new ResponsesClient(http, ApiKeyProfile("https://api.openai.com/v1"));
        Assert.Equal("openai|gpt-fixture|responses", official.Origin);

        // The same model on Chat Completions is another origin.
        Assert.NotEqual(official.Origin, ChatCompletionsClient.OriginFor(ApiKeyProfile("https://api.openai.com/v1") with { Protocol = "chat-completions" }));
    }

    [Fact]
    public void GetService_ReturnsTheClientItsMetadataAndTransport()
    {
        using var http = new HttpClient(new ResponsesHandler());
        using var client = new ResponsesClient(http, ApiKeyProfile());

        Assert.Same(client, client.GetService(typeof(ResponsesClient)));
        Assert.Same(client, client.GetService(typeof(IChatClient)));
        Assert.Same(client.Metadata, client.GetService(typeof(ChatClientMetadata)));
        Assert.Same(http, client.GetService(typeof(HttpClient)));
        Assert.Null(client.GetService(typeof(ChatCompletionsClient)));
    }

    // ---- GetResponseAsync ----

    [Fact]
    public async Task GetResponseAsync_AggregatesTheStreamIntoOneAssistantMessage()
    {
        using var client = Client(ResponsesHandler.Streams(ResponsesFixtures.Read("tool-loop-2")));

        var response = await client.GetResponseAsync(Go);

        var message = Assert.Single(response.Messages);
        Assert.Equal(ChatRole.Assistant, message.Role);
        Assert.StartsWith("msg_", message.MessageId);
        Assert.Equal(client.Origin, message.AdditionalProperties![OriginKey]);
        Assert.Equal(ChatFinishReason.ToolCalls, response.FinishReason);
        Assert.Equal(1300, response.Usage!.InputTokenCount);

        Assert.Equal(3, message.Contents.Count);
        var reasoning = Assert.IsType<TextReasoningContent>(message.Contents[0]);
        Assert.Equal("a.txt says alpha. Now b.txt.", reasoning.Text);
        using (var items = JsonDocument.Parse(reasoning.ProtectedData!))
        {
            Assert.True(JsonElement.DeepEquals(ResponsesFixtures.ReasoningItems("tool-loop-2")[0], Assert.Single(items.RootElement.EnumerateArray())));
        }

        Assert.Equal("Reading b.txt next.", Assert.IsType<TextContent>(message.Contents[1]).Text);
        Assert.Equal("call_fixture_read_b", Assert.IsType<FunctionCallContent>(message.Contents[2]).CallId);
    }
}
