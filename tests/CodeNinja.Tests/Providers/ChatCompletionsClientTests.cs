using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Providers;

public class ChatCompletionsClientTests
{
    [Theory]
    [InlineData("https://custom-one.example/v1", "custom")]
    [InlineData("https://api.deepseek.com/v1", "deepseek")]
    public async Task OriginForMatchesStreamingAndAggregatedStampsWithoutChangingProviderClassification(string endpoint, string provider)
    {
        var profile = new Profile(ModelId: "model", Provider: new(endpoint));
        using var http = new HttpClient(new DelegatingTestHandler((_, _) => Task.FromResult(
            CreateSseResponse("""{"choices":[{"delta":{"content":"answer"}}]}"""))));
        using var client = new ChatCompletionsClient(http, profile);
        Assert.Equal(provider, client.Provider);
        Assert.Equal(provider, client.Metadata.ProviderName);
        string expected = ChatCompletionsClient.OriginFor(profile);
        if (provider == "deepseek") Assert.Equal("deepseek|model|chat-completions", expected);
        else
        {
            Assert.NotEqual(expected, ChatCompletionsClient.OriginFor(profile with { Provider = new("https://custom-two.example/v1") }));
            Assert.Equal(expected, ChatCompletionsClient.OriginFor(profile with { Provider = new(endpoint + "/") }));
        }
        await foreach (var update in client.GetStreamingResponseAsync([new(ChatRole.User, "go")]))
            Assert.Equal(expected, update.AdditionalProperties!["cn.origin"]);
        var response = await client.GetResponseAsync([new(ChatRole.User, "go")]);
        Assert.Equal(expected, response.Messages[0].AdditionalProperties!["cn.origin"]);
    }

    private sealed class DelegatingTestHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Handler { get; set; }

        public DelegatingTestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            Handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Handler(request, cancellationToken);
        }
    }

    private static HttpResponseMessage CreateSseResponse(params string[] sseEvents)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        var sb = new StringBuilder();
        foreach (var evt in sseEvents)
        {
            sb.Append("data: ").Append(evt).Append("\n\n");
        }
        sb.Append("data: [DONE]\n\n");
        response.Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream");
        return response;
    }

    private sealed class FaultingStream : Stream
    {
        private readonly byte[] _initialData;
        private int _position;
        private readonly int _failAfterBytes;
        private readonly Exception _faultException;

        public FaultingStream(byte[] initialData, int failAfterBytes, Exception faultException)
        {
            _initialData = initialData;
            _failAfterBytes = failAfterBytes;
            _faultException = faultException;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _initialData.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        // Reading is synchronous at heart (an in-memory copy, then the fault); ReadAsync wraps it.
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _failAfterBytes)
            {
                throw _faultException;
            }

            int toCopy = Math.Min(count, _failAfterBytes - _position);
            toCopy = Math.Min(toCopy, _initialData.Length - _position);
            if (toCopy > 0)
            {
                Array.Copy(_initialData, _position, buffer, offset, toCopy);
                _position += toCopy;
                return toCopy;
            }

            throw _faultException;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return Task.FromResult(Read(buffer, offset, count));
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AC1_Streaming_TextReasoningAndToolCalls_AccumulatesAndSynthesizesIds()
    {
        // Given a fake SSE server streaming reasoning_content, content and tool-call deltas
        var chunk1 = """{"choices":[{"delta":{"reasoning_content":"Let me calculate"}}]}""";
        var chunk2 = """{"choices":[{"delta":{"reasoning_content":" the sum."}}]}""";
        var chunk3 = """{"choices":[{"delta":{"content":"The result "}}]}""";
        var chunk4 = """{"choices":[{"delta":{"content":"is: "}}]}""";
        // Tool call 0 fragmented across chunks
        var chunk5 = """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_original_123","type":"function","function":{"name":"Calculate","arguments":"{\"a\":"}}]}}]}""";
        var chunk6 = """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":" 10,"}}]}}]}""";
        var chunk7 = """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"b\":20}"}}]}}]}""";

        var handler = new DelegatingTestHandler((req, ct) => Task.FromResult(CreateSseResponse(chunk1, chunk2, chunk3, chunk4, chunk5, chunk6, chunk7)));
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.deepseek.com/v1/") };

        var profile = new Profile(
            ModelId: "deepseek-flash",
            Provider: new ProviderSettings(Endpoint: "https://api.deepseek.com/v1"),
            Protocol: "chat-completions"
        );

        var client = new ChatCompletionsClient(httpClient, profile, provider: "deepseek");

        // When ChatCompletionsClient streams
        var updates = new List<ChatResponseUpdate>();
        var streamOrder = new List<string>();

        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "10 + 20")]))
        {
            updates.Add(update);
            foreach (var content in update.Contents)
            {
                if (content is TextReasoningContent rc)
                {
                    streamOrder.Add($"reasoning:{rc.Text}");
                }
                else if (content is TextContent tc)
                {
                    streamOrder.Add($"text:{tc.Text}");
                }
                else if (content is FunctionCallContent fcc)
                {
                    streamOrder.Add($"tool:{fcc.Name}:{fcc.CallId}");
                }
            }
        }

        // Then text and reasoning arrive as streaming updates
        Assert.Contains("reasoning:Let me calculate", streamOrder);
        Assert.Contains("reasoning: the sum.", streamOrder);
        Assert.Contains("text:The result ", streamOrder);
        Assert.Contains("text:is: ", streamOrder);

        // Tool calls arrive as complete FunctionCallContent only at the end of the stream
        int lastTextIdx = streamOrder.FindLastIndex(s => s.StartsWith("text:"));
        int toolIdx = streamOrder.FindIndex(s => s.StartsWith("tool:"));
        Assert.True(lastTextIdx < toolIdx, "Tool call must be yielded only after streaming text/reasoning deltas complete.");

        var lastUpdate = updates.Last();
        var toolCall = Assert.IsType<FunctionCallContent>(Assert.Single(lastUpdate.Contents));
        Assert.Equal("call_original_123", toolCall.CallId);
        Assert.Equal("Calculate", toolCall.Name);
        Assert.NotNull(toolCall.Arguments);
        var argA = (JsonElement)toolCall.Arguments["a"]!;
        var argB = (JsonElement)toolCall.Arguments["b"]!;
        Assert.Equal(10, argA.GetInt32());
        Assert.Equal(20, argB.GetInt32());

        // And every attempt carries a fresh MessageId
        string messageId = updates[0].MessageId!;
        Assert.False(string.IsNullOrEmpty(messageId));
        Assert.All(updates, u => Assert.Equal(messageId, u.MessageId));

        // Provenance stamped
        Assert.Equal("deepseek|deepseek-flash|chat-completions", lastUpdate.AdditionalProperties?["cn.origin"]);
    }

    [Fact]
    public async Task AC1_EmptyAndReusedToolCallIds_SynthesizesUniqueCallIds()
    {
        // Given tool calls emitted with empty ID and then a reused ID
        var chunk1 = """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"","type":"function","function":{"name":"Tool1","arguments":"{}"}}]}}]}""";
        var chunk2 = """{"choices":[{"delta":{"tool_calls":[{"index":1,"id":"call_fixed_id","type":"function","function":{"name":"Tool2","arguments":"{}"}}]}}]}""";

        var handler = new DelegatingTestHandler((req, ct) => Task.FromResult(CreateSseResponse(chunk1, chunk2)));
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.deepseek.com/v1/") };

        var profile = new Profile(ModelId: "deepseek-flash");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "deepseek");

        // Turn 1
        var updates1 = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Turn 1")]))
        {
            updates1.Add(u);
        }

        var calls1 = updates1.SelectMany(u => u.Contents).OfType<FunctionCallContent>().ToList();
        Assert.Equal(2, calls1.Count);

        // Empty ID was synthesized as call_{Guid:N}
        Assert.StartsWith("call_", calls1[0].CallId);
        Assert.True(calls1[0].CallId.Length > 10);
        // Non-empty ID was kept
        Assert.Equal("call_fixed_id", calls1[1].CallId);

        // Turn 2: Server reuses "call_fixed_id"
        var chunk3 = """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_fixed_id","type":"function","function":{"name":"Tool2_Again","arguments":"{}"}}]}}]}""";
        handler.Handler = (req, ct) => Task.FromResult(CreateSseResponse(chunk3));

        var updates2 = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Turn 2")]))
        {
            updates2.Add(u);
        }

        var calls2 = updates2.SelectMany(u => u.Contents).OfType<FunctionCallContent>().ToList();
        var reusedCall = Assert.Single(calls2);

        // Reused ID must be synthesized to guarantee uniqueness across session
        Assert.NotEqual("call_fixed_id", reusedCall.CallId);
        Assert.StartsWith("call_", reusedCall.CallId);
        Assert.True(client.SessionCallIds.Contains("call_fixed_id"));
        Assert.True(client.SessionCallIds.Contains(reusedCall.CallId));
    }

    [Fact]
    public void AC1_EmptyOrInvalidArguments_PreservedInRawRepresentation()
    {
        var accumulator = new ToolCallAccumulator();

        // Call 0: Empty arguments
        accumulator.AddDelta(0, "call_0", "ToolEmpty", "");
        // Call 1: Invalid arguments JSON
        accumulator.AddDelta(1, "call_1", "ToolInvalid", "{not_valid_json: 123");
        // Call 2: Valid arguments JSON
        accumulator.AddDelta(2, "call_2", "ToolValid", "{\"ok\": true}");

        var calls = accumulator.GetFunctionCalls();
        Assert.Equal(3, calls.Count);

        // Call 0
        Assert.Equal("", calls[0].RawRepresentation);
        Assert.Null(calls[0].Arguments);

        // Call 1
        Assert.Equal("{not_valid_json: 123", calls[1].RawRepresentation);
        Assert.Null(calls[1].Arguments);

        // Call 2
        Assert.Equal("{\"ok\": true}", calls[2].RawRepresentation);
        Assert.NotNull(calls[2].Arguments);
        var okVal = (JsonElement)calls[2].Arguments!["ok"]!;
        Assert.True(okVal.GetBoolean());
    }

    [Fact]
    public void ToolCallAccumulator_UnparseableArguments_SetsException()
    {
        var accumulator = new ToolCallAccumulator();
        accumulator.AddDelta(0, "call_0", "Read", "{\"file_path\":");
        accumulator.AddDelta(1, "call_1", "Read", "[1, 2]");
        accumulator.AddDelta(2, "call_2", "Read", "");
        accumulator.AddDelta(3, "call_3", "Read", "{\"file_path\":\"/a\"}");

        var calls = accumulator.GetFunctionCalls();

        Assert.IsAssignableFrom<JsonException>(calls[0].Exception);
        Assert.Equal("{\"file_path\":", calls[0].RawRepresentation);
        Assert.IsAssignableFrom<JsonException>(calls[1].Exception);
        Assert.Null(calls[2].Exception);
        Assert.Null(calls[3].Exception);
    }

    [Fact]
    public async Task AC2_ReasoningReplay_ReplaysVerbatim_WhenSameModelAndProtocol()
    {
        // Given a transcript with assistant messages carrying TextReasoningContent
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;

        var handler = new DelegatingTestHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return CreateSseResponse("""{"choices":[{"delta":{"content":"ok"}}]}""");
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(
            ModelId: "deepseek-flash",
            Provider: new ProviderSettings(Endpoint: "https://api.deepseek.com/v1"),
            Protocol: "chat-completions"
        );
        var client = new ChatCompletionsClient(httpClient, profile, provider: "deepseek");

        var transcript = new List<ChatMessage>
        {
            new(ChatRole.User, "What is 2+2?"),
            new(ChatRole.Assistant, [
                new TextReasoningContent("Thinking about simple arithmetic... step 1: 2+2 = 4."),
                new TextContent("The answer is 4.")
            ])
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["cn.origin"] = "deepseek|deepseek-flash|chat-completions"
                }
            },
            new(ChatRole.User, "Now multiply by 3.")
        };

        // When the next request is built
        await foreach (var _ in client.GetStreamingResponseAsync(transcript)) { }

        // Then each assistant message is sent with its reasoning_content verbatim
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var messages = doc.RootElement.GetProperty("messages");
        Assert.Equal(3, messages.GetArrayLength());

        var assistantMsg = messages[1];
        Assert.Equal("assistant", assistantMsg.GetProperty("role").GetString());
        Assert.Equal("The answer is 4.", assistantMsg.GetProperty("content").GetString());
        Assert.Equal("Thinking about simple arithmetic... step 1: 2+2 = 4.", assistantMsg.GetProperty("reasoning_content").GetString());
    }

    [Fact]
    public async Task AC2_ReasoningReplay_StrippedWhenTargetingDifferentModelOrProtocol()
    {
        // Given transcript assistant turn from a different model origin (e.g. OpenAI o1 or Qwen)
        string? capturedBody = null;
        var handler = new DelegatingTestHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return CreateSseResponse("""{"choices":[{"delta":{"content":"ok"}}]}""");
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(
            ModelId: "deepseek-flash",
            Provider: new ProviderSettings(Endpoint: "https://api.deepseek.com/v1"),
            Protocol: "chat-completions"
        );
        var client = new ChatCompletionsClient(httpClient, profile, provider: "deepseek");

        var transcript = new List<ChatMessage>
        {
            new(ChatRole.User, "Explain recursion"),
            new(ChatRole.Assistant, [
                new TextReasoningContent("Reasoning produced by a different model"),
                new TextContent("Recursion is when a function calls itself.")
            ])
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["cn.origin"] = "openai|o1-preview|chat-completions"
                }
            },
            new(ChatRole.User, "Give an example")
        };

        await foreach (var _ in client.GetStreamingResponseAsync(transcript)) { }

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var assistantMsg = doc.RootElement.GetProperty("messages")[1];

        // Then reasoning_content is stripped because the origin model differs (AD-3)
        Assert.False(assistantMsg.TryGetProperty("reasoning_content", out _));
        Assert.Equal("Recursion is when a function calls itself.", assistantMsg.GetProperty("content").GetString());
    }

    [Fact]
    public async Task AC2_ReasoningReplay_PreservedWhenOriginNotSpecified()
    {
        // Transcript with reasoning but no cn.origin metadata (e.g. created in same session without stamp)
        string? capturedBody = null;
        var handler = new DelegatingTestHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return CreateSseResponse("""{"choices":[{"delta":{"content":"ok"}}]}""");
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "kimi-k3");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "kimi");

        var transcript = new List<ChatMessage>
        {
            new(ChatRole.User, "Question"),
            new(ChatRole.Assistant, [
                new TextReasoningContent("Internal reasoning without origin stamp"),
                new TextContent("Direct answer")
            ])
        };

        await foreach (var _ in client.GetStreamingResponseAsync(transcript)) { }

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var assistantMsg = doc.RootElement.GetProperty("messages")[1];

        // Kept verbatim
        Assert.True(assistantMsg.TryGetProperty("reasoning_content", out var rc));
        Assert.Equal("Internal reasoning without origin stamp", rc.GetString());
    }

    [Fact]
    public async Task AC3_ServerReturns429Or5xx_RetriesWithBackoffBeforeFirstSseEvent()
    {
        // Given the server returns 429 then 503 before succeeding
        int attempts = 0;
        var handler = new DelegatingTestHandler((req, ct) =>
        {
            attempts++;
            if (attempts == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            }
            if (attempts == 2)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            return Task.FromResult(CreateSseResponse("""{"choices":[{"delta":{"content":"Success after retries"}}]}"""));
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "deepseek-flash");
        var client = new ChatCompletionsClient(
            httpClient,
            profile,
            provider: "deepseek",
            maxRetries: 3,
            initialBackoff: TimeSpan.FromMilliseconds(1) // Fast for testing
        );

        // When request runs
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hello")]))
        {
            updates.Add(u);
        }

        // Then retries up to configured limit and succeeds
        Assert.Equal(3, attempts);
        var textContent = Assert.IsType<TextContent>(Assert.Single(updates[0].Contents));
        Assert.Equal("Success after retries", textContent.Text);
    }

    [Fact]
    public async Task AC3_RetriesExhausted_RethrowsHttpRequestException()
    {
        int attempts = 0;
        var handler = new DelegatingTestHandler((req, ct) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "deepseek-flash");
        var client = new ChatCompletionsClient(
            httpClient,
            profile,
            provider: "deepseek",
            maxRetries: 2,
            initialBackoff: TimeSpan.FromMilliseconds(1)
        );

        // When retries exhausted, rethrow HttpRequestException
        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hello")])) { }
        });

        // Initial attempt (1) + 2 retries = 3 attempts total
        Assert.Equal(3, attempts);
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
    }

    [Fact]
    public async Task AC3_NonTransientStatus_DoesNotRetry()
    {
        int attempts = 0;
        var handler = new DelegatingTestHandler((req, ct) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "deepseek-flash");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "deepseek", maxRetries: 3);

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hello")])) { }
        });

        // 400 Bad Request is not transient; never retries
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task AC4_StreamBreakAfterFirstSseEvent_RaisesTurnFailureException_WithoutRetry()
    {
        // Given stream breaks after the first SSE event
        int requestCount = 0;
        string sseChunk1 = "data: {\"choices\":[{\"delta\":{\"content\":\"First chunk\"}}]}\n\n";
        byte[] sseBytes = Encoding.UTF8.GetBytes(sseChunk1);

        var handler = new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            var faultingStream = new FaultingStream(sseBytes, sseBytes.Length, new IOException("Connection terminated mid-stream"));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(faultingStream)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "deepseek-flash");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "deepseek", maxRetries: 3);

        var receivedUpdates = new List<ChatResponseUpdate>();

        // When stream breaks after first SSE event
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Test break")]))
            {
                receivedUpdates.Add(update);
            }
        });

        // Then client does not retry and raises TurnFailureException
        Assert.Single(receivedUpdates);
        Assert.Equal("First chunk", (receivedUpdates[0].Contents[0] as TextContent)?.Text);
        Assert.Equal(1, requestCount); // No retry attempted!
        Assert.IsType<IOException>(ex.InnerException);
    }

    [Fact]
    public async Task AC5_ProfileExtrasAndReasoningEffort_AppearOnWire_AndProvenanceStamped()
    {
        // Given a profile with extras and reasoningEffort
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;

        var handler = new DelegatingTestHandler(async (req, ct) =>
        {
            capturedRequest = req;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return CreateSseResponse("""{"choices":[{"delta":{"content":"Profile options tested"}}]}""");
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(
            ModelId: "qwen3.8",
            Provider: new ProviderSettings(Endpoint: "https://dashscope.aliyuncs.com/compatible-mode/v1"),
            Protocol: "chat-completions",
            ReasoningEffort: "high",
            Extras: new Dictionary<string, object?>
            {
                ["top_k"] = 20,
                ["preserve_thinking"] = true,
                ["parallel_tool_calls"] = false,
                ["sessionAffinity"] = "cluster-pod-1234",
                ["unsupported_delegate"] = new Func<int>(() => 42) // Unsupported type, must be skipped
            }
        );

        var client = new ChatCompletionsClient(httpClient, profile, provider: "dashscope");

        // When request is built
        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hello Qwen")]))
        {
            updates.Add(u);
        }

        // Then request JSON body contains specified fields
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var root = doc.RootElement;

        Assert.Equal("high", root.GetProperty("reasoning_effort").GetString());
        Assert.Equal(20, root.GetProperty("top_k").GetInt32());
        Assert.True(root.GetProperty("preserve_thinking").GetBoolean());
        Assert.False(root.GetProperty("parallel_tool_calls").GetBoolean());

        // And HTTP request headers contain affinity header
        Assert.NotNull(capturedRequest);
        Assert.True(capturedRequest.Headers.Contains("session-affinity") || capturedRequest.Headers.Contains("x-session-affinity"));
        string affinityVal = capturedRequest.Headers.GetValues("session-affinity").FirstOrDefault()
            ?? capturedRequest.Headers.GetValues("x-session-affinity").First();
        Assert.Equal("cluster-pod-1234", affinityVal);

        // Affinity header must NOT be duplicated in JSON body
        Assert.False(root.TryGetProperty("sessionAffinity", out _));

        // Unsupported types skipped
        Assert.False(root.TryGetProperty("unsupported_delegate", out _));

        // Each assistant message is stamped with cn.origin = provider|model|protocol
        var update = Assert.Single(updates);
        Assert.Equal("dashscope|qwen3.8|chat-completions", update.AdditionalProperties?["cn.origin"]);
    }

    [Fact]
    public void AC6_ToolCallAccumulator_PreservesMitAttributionHeader()
    {
        // Given SSE parsing uses in-box System.Net.ServerSentEvents,
        // and tool-call assembly adapted from MEAI OpenAIChatClient.cs keeps the MIT attribution header
        string sourcePath = Path.Combine(AppContext.BaseDirectory, "../../../../../src/CodeNinja/Providers/ToolCallAccumulator.cs");
        if (!File.Exists(sourcePath))
        {
            // Fallback to relative from working directory
            sourcePath = "src/CodeNinja/Providers/ToolCallAccumulator.cs";
        }

        Assert.True(File.Exists(sourcePath), $"File {sourcePath} must exist.");
        string firstLine = File.ReadLines(sourcePath).First();
        Assert.Equal("// Licensed to the .NET Foundation under one or more agreements.", firstLine);
        string secondLine = File.ReadLines(sourcePath).Skip(1).First();
        Assert.Equal("// The .NET Foundation licenses this file to you under the MIT license.", secondLine);
    }

    [Fact]
    public async Task Streaming_MalformedChunks_ThrowsTurnFailureException()
    {
        var chunk1 = """{"choices":[{"delta":{"content":"Valid before"}}]}""";
        var chunk2 = """{malformed_json_without_quotes}""";
        var chunk3 = """{"choices":[{"delta":{"content":" Valid after"}}]}""";

        var handler = new DelegatingTestHandler((req, ct) => Task.FromResult(CreateSseResponse(chunk1, chunk2, chunk3)));
        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "test-model");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "custom");

        var texts = new List<string>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                texts.AddRange(update.Contents.OfType<TextContent>().Select(t => t.Text!));
            }
        });

        Assert.Equal(["Valid before"], texts);
        Assert.IsAssignableFrom<JsonException>(ex.InnerException);
        Assert.Contains("malformed JSON chunk", ex.Message);
    }

    [Fact]
    public async Task GetResponseAsync_AggregatesStreamingUpdates_IntoCompleteResponse()
    {
        var chunk1 = """{"choices":[{"delta":{"reasoning_content":"Thinking..."}}]}""";
        var chunk2 = """{"choices":[{"delta":{"content":"Hello world!"}}]}""";
        var chunk3 = """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_read","type":"function","function":{"name":"Read","arguments":"{\"path\":\"test.cs\"}"}}]}}]}""";

        var handler = new DelegatingTestHandler((req, ct) => Task.FromResult(CreateSseResponse(chunk1, chunk2, chunk3)));
        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "glm-5.3", Protocol: "chat-completions");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "zhipu");

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "Read test.cs")]);

        Assert.NotNull(response);
        Assert.Equal("glm-5.3", response.ModelId);
        Assert.Equal("zhipu|glm-5.3|chat-completions", response.AdditionalProperties?["cn.origin"]);

        var message = Assert.Single(response.Messages);
        Assert.Equal(ChatRole.Assistant, message.Role);
        Assert.Equal("zhipu|glm-5.3|chat-completions", message.AdditionalProperties?["cn.origin"]);
        Assert.NotNull(message.MessageId);

        // Reasoning, text, and tool call all present
        Assert.Contains(message.Contents, c => c is TextReasoningContent rc && rc.Text == "Thinking...");
        Assert.Contains(message.Contents, c => c is TextContent tc && tc.Text == "Hello world!");
        Assert.Contains(message.Contents, c => c is FunctionCallContent fcc && fcc.CallId == "call_read" && fcc.Name == "Read");
    }

    [Fact]
    public async Task ChatOptions_ToolsAndToolMode_SerializedOnWire()
    {
        string? capturedBody = null;
        var handler = new DelegatingTestHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return CreateSseResponse("""{"choices":[{"delta":{"content":"ok"}}]}""");
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "kimi-k3");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "kimi");

        var tool1 = AIFunctionFactory.Create((string file_path) => "file content", "Read", "Reads a file");
        var options = new ChatOptions
        {
            Tools = [tool1],
            ToolMode = ChatToolMode.Auto
        };

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Use tool")], options)) { }

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("tools", out var tools));
        Assert.Equal(1, tools.GetArrayLength());
        var toolElem = tools[0];
        Assert.Equal("function", toolElem.GetProperty("type").GetString());
        var fnElem = toolElem.GetProperty("function");
        Assert.Equal("Read", fnElem.GetProperty("name").GetString());
        Assert.Equal("Reads a file", fnElem.GetProperty("description").GetString());

        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
    }

    [Fact]
    public async Task MultiTurn_AssistantToolCallsAndToolResults_SerializedCorrectlyOnWire()
    {
        string? capturedBody = null;
        var handler = new DelegatingTestHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return CreateSseResponse("""{"choices":[{"delta":{"content":"Final answer"}}]}""");
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "glm-5.3", Protocol: "chat-completions");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "zhipu");

        var toolCall1 = new FunctionCallContent("call_1", "Read", new Dictionary<string, object?> { ["path"] = "file.cs" });
        var toolCall2 = new FunctionCallContent("call_2", "NoArgs") { RawRepresentation = "" }; // empty raw args should fallback to "{}"

        var transcript = new List<ChatMessage>
        {
            new(ChatRole.User, "Do tasks"),
            new(ChatRole.Assistant, [
                new TextReasoningContent("Need to call tools"),
                toolCall1,
                toolCall2
            ])
            {
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["cn.origin"] = "zhipu|glm-5.3|chat-completions"
                }
            },
            new(ChatRole.Tool, [
                new FunctionResultContent("call_1", "class Sample {}"),
                new FunctionResultContent("call_2", new { status = "ok", count = 42 }) // non-string result serialized to JSON
            ]),
            new(new ChatRole("custom-role"), "Custom role text"),
            new(ChatRole.User, "Continue")
        };

        await foreach (var _ in client.GetStreamingResponseAsync(transcript)) { }

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var messages = doc.RootElement.GetProperty("messages");

        // Message 1: Assistant with tool calls
        var assistantMsg = messages[1];
        Assert.Equal("assistant", assistantMsg.GetProperty("role").GetString());
        // "content": null must be preserved when tool_calls is present
        Assert.Equal(JsonValueKind.Null, assistantMsg.GetProperty("content").ValueKind);
        Assert.Equal("Need to call tools", assistantMsg.GetProperty("reasoning_content").GetString());

        var toolCallsJson = assistantMsg.GetProperty("tool_calls");
        Assert.Equal(2, toolCallsJson.GetArrayLength());
        Assert.Equal("{\"path\":\"file.cs\"}", toolCallsJson[0].GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal("{}", toolCallsJson[1].GetProperty("function").GetProperty("arguments").GetString()); // fell back to "{}"

        // Message 2 & 3: Tool results
        var toolMsg1 = messages[2];
        Assert.Equal("tool", toolMsg1.GetProperty("role").GetString());
        Assert.Equal("call_1", toolMsg1.GetProperty("tool_call_id").GetString());
        Assert.Equal("class Sample {}", toolMsg1.GetProperty("content").GetString());

        var toolMsg2 = messages[3];
        Assert.Equal("tool", toolMsg2.GetProperty("role").GetString());
        Assert.Equal("call_2", toolMsg2.GetProperty("tool_call_id").GetString());
        Assert.Contains("\"status\":\"ok\"", toolMsg2.GetProperty("content").GetString());
        Assert.Contains("\"count\":42", toolMsg2.GetProperty("content").GetString());

        // Message 4: Custom role
        var customMsg = messages[4];
        Assert.Equal("custom-role", customMsg.GetProperty("role").GetString());
        Assert.Equal("Custom role text", customMsg.GetProperty("content").GetString());
    }

    [Fact]
    public async Task OutboundRequestUri_AndRequiredChatToolMode_SerializedCorrectly()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;

        var handler = new DelegatingTestHandler(async (req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return CreateSseResponse("""{"choices":[{"delta":{"content":"ok"}}]}""");
        });

        // Test base address without trailing slash: should still correctly append /chat/completions without dropping /v1
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/v1") };
        var profile = new Profile(ModelId: "test-model");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "custom");

        var tool = AIFunctionFactory.Create(() => "res", "MyTool");
        var options = new ChatOptions
        {
            Tools = [tool],
            ToolMode = ChatToolMode.RequireSpecific("MyTool"),
            MaxOutputTokens = 500,
            StopSequences = ["STOP", "END"]
        };

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")], options)) { }

        // RequestUri check
        Assert.NotNull(capturedUri);
        Assert.Equal("http://localhost:5000/v1/chat/completions", capturedUri.AbsoluteUri);

        // RequiredChatToolMode with specific function check, max_tokens, and stop check
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var root = doc.RootElement;

        var toolChoice = root.GetProperty("tool_choice");
        Assert.Equal("function", toolChoice.GetProperty("type").GetString());
        Assert.Equal("MyTool", toolChoice.GetProperty("function").GetProperty("name").GetString());

        Assert.Equal(500, root.GetProperty("max_tokens").GetInt32());
        var stopSeq = root.GetProperty("stop");
        Assert.Equal("STOP", stopSeq[0].GetString());
        Assert.Equal("END", stopSeq[1].GetString());
    }

    [Fact]
    public async Task OutboundRequestUri_EndpointWithTrailingSlash_AppendsCleanly()
    {
        Uri? capturedUri = null;
        var handler = new DelegatingTestHandler((req, ct) =>
        {
            capturedUri = req.RequestUri;
            return Task.FromResult(CreateSseResponse("""{"choices":[{"delta":{"content":"ok"}}]}"""));
        });

        var httpClient = new HttpClient(handler);
        var profile = new Profile(
            ModelId: "test-model",
            Provider: new ProviderSettings(Endpoint: "https://api.moonshot.cn/v1/chat/completions/")
        );
        var client = new ChatCompletionsClient(httpClient, profile, provider: "moonshot");

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }

        Assert.NotNull(capturedUri);
        Assert.Equal("https://api.moonshot.cn/v1/chat/completions", capturedUri.AbsoluteUri);
    }

    [Fact]
    public async Task SSE_ServerErrorPayloadOrEvent_ThrowsTurnFailureException()
    {
        // 1. Payload with {"error": {"message": "rate limit"}}
        var errorChunk = """{"error":{"message":"Rate limit exceeded","type":"requests"}}""";
        var handler1 = new DelegatingTestHandler((req, ct) => Task.FromResult(CreateSseResponse(errorChunk)));
        var client1 = new ChatCompletionsClient(new HttpClient(handler1), new Profile(ModelId: "test"), provider: "custom");

        var ex1 = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var _ in client1.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }
        });
        Assert.Contains("Rate limit exceeded", ex1.Message);

        // 2. Event with event: error
        var sseErrorResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("event: error\ndata: {\"message\":\"Internal cluster error\"}\n\n", Encoding.UTF8, "text/event-stream")
        };
        var handler2 = new DelegatingTestHandler((req, ct) => Task.FromResult(sseErrorResponse));
        var client2 = new ChatCompletionsClient(new HttpClient(handler2), new Profile(ModelId: "test"), provider: "custom");

        var ex2 = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var _ in client2.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }
        });
        Assert.Contains("error", ex2.Message);
    }

    [Fact]
    public async Task FinishReason_ParsedAndPropagated_ToUpdatesAndChatResponse()
    {
        var chunk1 = """{"choices":[{"delta":{"content":"Hello"},"finish_reason":null}]}""";
        var chunk2 = """{"choices":[{"delta":{},"finish_reason":"stop"}]}""";

        var handler = new DelegatingTestHandler((req, ct) => Task.FromResult(CreateSseResponse(chunk1, chunk2)));
        var client = new ChatCompletionsClient(new HttpClient(handler), new Profile(ModelId: "test"), provider: "custom");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
        {
            updates.Add(u);
        }

        Assert.Equal(ChatFinishReason.Stop, updates.Last().FinishReason);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
        Assert.Equal(ChatFinishReason.Stop, response.FinishReason);
        // Text is coalesced into single TextContent
        Assert.Single(response.Messages[0].Contents);
        Assert.Equal("Hello", (response.Messages[0].Contents[0] as TextContent)?.Text);
    }

    [Fact]
    public void MetadataAndGetService_ReturnsConfiguredValues()
    {
        var httpClient = new HttpClient();
        var profile = new Profile(ModelId: "kimi-k3");
        var client = new ChatCompletionsClient(httpClient, profile, provider: "kimi");

        Assert.Equal("kimi", client.Metadata.ProviderName);
        Assert.Equal("kimi-k3", client.Metadata.DefaultModelId);

        var metaService = client.GetService(typeof(ChatClientMetadata));
        Assert.Same(client.Metadata, metaService);
    }

    [Fact]
    public void ToolCallAccumulator_AllowTrailingCommas_ParsesArguments()
    {
        var accumulator = new ToolCallAccumulator();
        accumulator.AddDelta(0, "call_1", "Func", "{\"arg1\": 10, \"arg2\": true,}"); // trailing comma

        var calls = accumulator.GetFunctionCalls();
        var call = Assert.Single(calls);
        Assert.NotNull(call.Arguments);
        var arg1 = (JsonElement)call.Arguments["arg1"]!;
        Assert.Equal(10, arg1.GetInt32());
    }

    // DW-15: SSE terminal signal and tool-call delta index validation

    private static HttpResponseMessage CreateRawSseResponse(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
        };
    }

    private static string SseEvents(params string[] events)
    {
        var sb = new StringBuilder();
        foreach (var evt in events)
        {
            sb.Append("data: ").Append(evt).Append("\n\n");
        }
        return sb.ToString();
    }

    private static ChatCompletionsClient CreateClient(DelegatingTestHandler handler, int maxRetries = 3)
    {
        var httpClient = new HttpClient(handler);
        var profile = new Profile(ModelId: "deepseek-flash");
        return new ChatCompletionsClient(httpClient, profile, provider: "deepseek", maxRetries: maxRetries);
    }

    [Fact]
    public async Task DW15_CleanEofAfterContent_WithoutTerminalSignal_ThrowsAfterContent_WithoutRetry()
    {
        int requestCount = 0;
        var body = SseEvents(
            """{"choices":[{"delta":{"content":"Partial "}}]}""",
            """{"choices":[{"delta":{"content":"answer"}}]}""");
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse(body));
        }));

        var updates = new List<ChatResponseUpdate>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                updates.Add(update);
            }
        });

        Assert.Contains("ended without", ex.Message);
        Assert.Equal(new[] { "Partial ", "answer" }, updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task DW15_CleanEofWithToolDeltas_WithoutTerminalSignal_EmitsNoFunctionCalls()
    {
        int requestCount = 0;
        var body = SseEvents(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"Read","arguments":"{\"path\":"}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"a.txt\"}"}}]}}]}""");
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse(body));
        }));

        var updates = new List<ChatResponseUpdate>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                updates.Add(update);
            }
        });

        Assert.Contains("ended without", ex.Message);
        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task DW15_EmptyOkBody_ThrowsTurnFailure_WithoutRetry()
    {
        int requestCount = 0;
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse(string.Empty));
        }));

        var updates = new List<ChatResponseUpdate>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                updates.Add(update);
            }
        });

        Assert.Contains("ended without", ex.Message);
        Assert.Empty(updates);
        Assert.Equal(1, requestCount);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("tool_calls")]
    [InlineData("some_vendor_reason")]
    public async Task DW15_FinishReasonThenEof_WithoutDone_CompletesAndEmitsToolCalls(string finishReason)
    {
        var body = SseEvents(
            """{"choices":[{"delta":{"content":"Calling tool"}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_fr","function":{"name":"Read","arguments":"{\"path\":\"a.txt\"}"}}]}}]}""",
            $$"""{"choices":[{"delta":{},"finish_reason":"{{finishReason}}"}]}""");
        var client = CreateClient(new DelegatingTestHandler((req, ct) => Task.FromResult(CreateRawSseResponse(body))));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        var call = Assert.Single(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal("Read", call.Name);
        Assert.Equal("call_fr", call.CallId);
        var expected = finishReason switch
        {
            "stop" => ChatFinishReason.Stop,
            "tool_calls" => ChatFinishReason.ToolCalls,
            _ => new ChatFinishReason(finishReason)
        };
        var actual = Assert.Single(updates, u => u.FinishReason != null).FinishReason;
        Assert.Equal(expected.ToString(), actual.ToString());
    }

    [Fact]
    public async Task DW15_ChoiceFinishReasonWithoutDelta_ThenEof_CompletesNormally()
    {
        var body = SseEvents(
            """{"choices":[{"delta":{"content":"Done"}}]}""",
            """{"choices":[{"finish_reason":"stop"}]}""");
        var client = CreateClient(new DelegatingTestHandler((req, ct) => Task.FromResult(CreateRawSseResponse(body))));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.Stop);
    }

    [Fact]
    public async Task DW15_DeltaLevelFinishReason_ThenEof_CompletesNormally()
    {
        var body = SseEvents(
            """{"choices":[{"delta":{"content":"Done","finish_reason":"stop"}}]}""");
        var client = CreateClient(new DelegatingTestHandler((req, ct) => Task.FromResult(CreateRawSseResponse(body))));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.Stop);
    }

    [Fact]
    public async Task DW15_DoneWithoutFinishReason_CompletesNormally()
    {
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
            Task.FromResult(CreateSseResponse("""{"choices":[{"delta":{"content":"Hello"}}]}"""))));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal("Hello", Assert.Single(updates.SelectMany(u => u.Contents).OfType<TextContent>()).Text);
    }

    [Theory]
    [InlineData("""{"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":"0","id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":1.5,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":-1,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":null,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":3000000000,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":true,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":{},"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":1.0,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":2147483648,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":[],"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    public async Task DW15_InvalidToolCallIndex_ThrowsTurnFailure_WithInvalidDataInner(string toolCallJson)
    {
        int requestCount = 0;
        var chunk = """{"choices":[{"delta":{"tool_calls":[""" + toolCallJson + """]}}]}""";
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            // Includes [DONE] so the only failure cause is the invalid index.
            return Task.FromResult(CreateSseResponse(chunk, """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}"""));
        }));

        var updates = new List<ChatResponseUpdate>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                updates.Add(update);
            }
        });

        Assert.IsType<InvalidDataException>(ex.InnerException);
        Assert.Contains("index", ex.Message);
        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal(1, requestCount);
    }

    [Theory]
    [InlineData("""{"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":"0","id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":1.5,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":-1,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":null,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":3000000000,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":true,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":{},"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":1.0,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":2147483648,"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    [InlineData("""{"index":[],"id":"c","function":{"name":"Read","arguments":"{}"}}""")]
    public void DW15_ToolCallAccumulator_InvalidIndex_ThrowsInvalidData_AndAccumulatesNothing(string toolCallJson)
    {
        var accumulator = new ToolCallAccumulator();
        using var doc = JsonDocument.Parse(toolCallJson);

        var ex = Assert.Throws<InvalidDataException>(() => accumulator.AddDelta(doc.RootElement));

        Assert.Contains("index", ex.Message);
        Assert.False(accumulator.HasCalls);
    }

    [Fact]
    public async Task DW17_DoneOnly_CompletesWithNoContent()
    {
        int requestCount = 0;
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse("data: [DONE]\n\n"));
        }));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        Assert.Empty(updates.SelectMany(u => u.Contents));
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task DW17_DataAfterDone_IsIgnored()
    {
        var body = SseEvents(
            """{"choices":[{"delta":{"content":"A"}}]}""",
            "[DONE]",
            // Would throw an invalid tool call delta failure if it were parsed.
            """{"choices":[{"delta":{"tool_calls":[{"index":-1,"id":"c","function":{"name":"Read","arguments":"{}"}}]}}]}""");
        var client = CreateClient(new DelegatingTestHandler((req, ct) => Task.FromResult(CreateRawSseResponse(body))));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(new[] { "A" }, updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
    }

    [Theory]
    [InlineData("data: {\"choices\":[]}\n\n")]
    [InlineData("data: {\"choices\":[{\"delta\":{\"content\":\"x\"},\"finish_reason\":\"\"}]}\n\n")]
    [InlineData(": ping\n\n")]
    [InlineData("data: \n\n")]
    public async Task DW17_NoTerminalSignalBeforeEof_ThrowsTurnFailure_WithoutRetry(string body)
    {
        int requestCount = 0;
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse(body));
        }));

        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
            }
        });

        Assert.Contains("ended without a terminal signal", ex.Message);
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task DW17_InvalidIndexMidStream_YieldsEarlierContent_ThenThrows()
    {
        int requestCount = 0;
        var body = SseEvents(
            """{"choices":[{"delta":{"content":"Hi"}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":-1,"id":"c","function":{"name":"Read","arguments":"{}"}}]}}]}""",
            """{"choices":[{"delta":{},"finish_reason":"tool_calls"}]}""");
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse(body));
        }));

        var updates = new List<ChatResponseUpdate>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                updates.Add(update);
            }
        });

        Assert.Equal(new[] { "Hi" }, updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.IsType<InvalidDataException>(ex.InnerException);
        Assert.Contains("index", ex.Message);
        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public void DW15_ToolCallAccumulator_ValidIndices_AccumulateSeparately()
    {
        var accumulator = new ToolCallAccumulator();
        using var d0 = JsonDocument.Parse("""{"index":0,"id":"a","function":{"name":"A","arguments":"{}"}}""");
        using var d1 = JsonDocument.Parse("""{"index":1,"id":"b","function":{"name":"B","arguments":"{}"}}""");

        accumulator.AddDelta(d0.RootElement);
        accumulator.AddDelta(d1.RootElement);

        var calls = accumulator.GetFunctionCalls();
        Assert.Equal(new[] { "A", "B" }, calls.Select(c => c.Name));
    }

    // DW-30 & DW-31: SSE stream error resilience against malformed chunks and post-terminal transport failures

    [Theory]
    [InlineData("data: {not json\n\n")]
    [InlineData("data: {\"choices\": [broken json\n\n")]
    [InlineData("data: {\"choices\":[{\"delta\":{not valid\n\n")]
    public async Task DW30_MalformedJsonChunk_BeforeTerminalSignal_ThrowsTurnFailureException_WithoutRetry(string body)
    {
        int requestCount = 0;
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse(body));
        }));

        var updates = new List<ChatResponseUpdate>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                updates.Add(update);
            }
        });

        Assert.Empty(updates);
        Assert.IsAssignableFrom<JsonException>(ex.InnerException);
        Assert.Contains("malformed JSON chunk", ex.Message);
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task DW30_MalformedJsonChunk_MidStream_YieldsEarlierContent_ThenThrowsTurnFailureException()
    {
        int requestCount = 0;
        var body = SseEvents(
            """{"choices":[{"delta":{"content":"Hello"}}]}""",
            """{corrupted_json_midstream}""",
            """[DONE]""");

        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse(body));
        }));

        var updates = new List<ChatResponseUpdate>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                updates.Add(update);
            }
        });

        Assert.Equal(new[] { "Hello" }, updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.IsAssignableFrom<JsonException>(ex.InnerException);
        Assert.Contains("malformed JSON chunk", ex.Message);
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task DW30_MalformedJsonChunk_WithToolDeltas_DoesNotEmitToolCalls()
    {
        int requestCount = 0;
        var body = SseEvents(
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"c1","type":"function","function":{"name":"ReadFile","arguments":"{\"path\":\"a.txt\"}"}}]}}]}""",
            """{bad json}""",
            """[DONE]""");

        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse(body));
        }));

        var updates = new List<ChatResponseUpdate>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                updates.Add(update);
            }
        });

        Assert.IsAssignableFrom<JsonException>(ex.InnerException);
        Assert.Contains("malformed JSON chunk", ex.Message);
        Assert.Empty(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task DW31_TransportException_AfterChoiceFinishReason_SucceedsGracefully()
    {
        string sseChunk = "data: {\"choices\":[{\"delta\":{\"content\":\"Final answer\"},\"finish_reason\":\"stop\"}]}\n\n";
        byte[] sseBytes = Encoding.UTF8.GetBytes(sseChunk);

        int requestCount = 0;
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            var faultingStream = new FaultingStream(sseBytes, sseBytes.Length, new IOException("Connection terminated after finish_reason"));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(faultingStream)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        }));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(1, requestCount);
        Assert.Equal(new[] { "Final answer" }, updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.Stop);
    }

    [Fact]
    public async Task DW31_TransportException_AfterDeltaFinishReason_SucceedsGracefully()
    {
        string sseChunk = "data: {\"choices\":[{\"delta\":{\"content\":\"Completed text\",\"finish_reason\":\"stop\"}}]}\n\n";
        byte[] sseBytes = Encoding.UTF8.GetBytes(sseChunk);

        int requestCount = 0;
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            var faultingStream = new FaultingStream(sseBytes, sseBytes.Length, new IOException("Connection terminated after delta finish_reason"));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(faultingStream)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        }));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(1, requestCount);
        Assert.Equal(new[] { "Completed text" }, updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.Stop);
    }

    [Fact]
    public async Task DW31_TransportException_AfterToolCallsFinishReason_EmitsToolCallsAndCompletesGracefully()
    {
        string chunk1 = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_abc\",\"type\":\"function\",\"function\":{\"name\":\"ExecuteTool\",\"arguments\":\"{\\\"key\\\":\\\"val\\\"}\"}}]}}]}\n\n";
        string chunk2 = "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n";
        byte[] sseBytes = Encoding.UTF8.GetBytes(chunk1 + chunk2);

        int requestCount = 0;
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            var faultingStream = new FaultingStream(sseBytes, sseBytes.Length, new IOException("Connection terminated after tool_calls finish_reason"));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(faultingStream)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        }));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(1, requestCount);
        var toolCalls = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().ToList();
        Assert.Single(toolCalls);
        Assert.Equal("ExecuteTool", toolCalls[0].Name);
        Assert.Equal("call_abc", toolCalls[0].CallId);
        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.ToolCalls);
    }

    [Fact]
    public async Task DW31_TransportException_BeforeFinishReason_ThrowsTurnFailureException()
    {
        string sseChunk = "data: {\"choices\":[{\"delta\":{\"content\":\"Interrupted content\"}}]}\n\n";
        byte[] sseBytes = Encoding.UTF8.GetBytes(sseChunk);

        int requestCount = 0;
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            var faultingStream = new FaultingStream(sseBytes, sseBytes.Length, new IOException("Socket dropped prematurely"));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(faultingStream)
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        }));

        var updates = new List<ChatResponseUpdate>();
        var ex = await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
            {
                updates.Add(update);
            }
        });

        Assert.Equal(new[] { "Interrupted content" }, updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.IsType<IOException>(ex.InnerException);
        Assert.Contains("interrupted after first event", ex.Message);
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task DW30_31_MalformedChunk_AfterFinishReason_IsIgnored()
    {
        var body = SseEvents(
            """{"choices":[{"delta":{"content":"Done"},"finish_reason":"stop"}]}""",
            """{malformed_json_after_finish}""",
            """[DONE]""");

        int requestCount = 0;
        var client = CreateClient(new DelegatingTestHandler((req, ct) =>
        {
            requestCount++;
            return Task.FromResult(CreateRawSseResponse(body));
        }));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")]))
        {
            updates.Add(update);
        }

        Assert.Equal(new[] { "Done" }, updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text));
        Assert.Contains(updates, u => u.FinishReason == ChatFinishReason.Stop);
        Assert.Equal(1, requestCount);
    }

    private const string UsageChunk =
        """{"choices":[],"usage":{"prompt_tokens":300,"completion_tokens":40,"total_tokens":340,"prompt_tokens_details":{"cached_tokens":256},"completion_tokens_details":{"reasoning_tokens":12}}}""";

    private static (ChatCompletionsClient Client, Func<string?> Body) UsageClient(Profile? profile, params string[] chunks)
    {
        string? body = null;
        var handler = new DelegatingTestHandler(async (req, ct) =>
        {
            body = await req.Content!.ReadAsStringAsync(ct);
            return CreateSseResponse(chunks);
        });
        var client = new ChatCompletionsClient(new HttpClient(handler),
            profile ?? new Profile(ModelId: "m", Provider: new ProviderSettings("https://api.fireworks.ai/inference/v1")));
        return (client, () => body);
    }

    [Fact]
    public async Task UsageStreamed_YieldsOneFinalUsageContentAfterTextAndCalls()
    {
        var (client, _) = UsageClient(null,
            """{"choices":[{"delta":{"content":"Reading"}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_u1","type":"function","function":{"name":"Read","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}""",
            UsageChunk);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")]))
        {
            updates.Add(update);
        }

        var last = updates[^1];
        var usage = Assert.IsType<UsageContent>(Assert.Single(last.Contents)).Details;
        Assert.Equal(300, usage.InputTokenCount);
        Assert.Equal(40, usage.OutputTokenCount);
        Assert.Equal(340, usage.TotalTokenCount);
        Assert.Equal(256, usage.CachedInputTokenCount);
        Assert.Equal(12, usage.ReasoningTokenCount);
        Assert.Single(updates, u => u.Contents.OfType<UsageContent>().Any());
        Assert.True(updates.FindIndex(u => u.Contents.OfType<FunctionCallContent>().Any()) < updates.Count - 1);
        Assert.Equal(updates[0].MessageId, last.MessageId);
        Assert.Equal(updates[0].AdditionalProperties!["cn.origin"], last.AdditionalProperties!["cn.origin"]);
    }

    [Fact]
    public async Task UsageWithoutDetails_LeavesCachedAndReasoningNull()
    {
        var (client, _) = UsageClient(null,
            """{"choices":[{"delta":{"content":"hi"},"finish_reason":"stop"}]}""",
            """{"choices":[],"usage":{"prompt_tokens":10,"completion_tokens":2}}""");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])) updates.Add(update);

        var usage = updates.SelectMany(u => u.Contents).OfType<UsageContent>().Single().Details;
        Assert.Equal(10, usage.InputTokenCount);
        Assert.Null(usage.TotalTokenCount);
        Assert.Null(usage.CachedInputTokenCount);
        Assert.Null(usage.ReasoningTokenCount);
    }

    [Fact]
    public async Task NoUsage_YieldsNoUsageContent()
    {
        var (client, _) = UsageClient(null, """{"choices":[{"delta":{"content":"hi"},"finish_reason":"stop"}]}""");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])) updates.Add(update);

        Assert.DoesNotContain(updates, u => u.Contents.OfType<UsageContent>().Any());
    }

    [Fact]
    public async Task GetResponseAsync_PutsUsageInResponseUsage_NotInTheMessage()
    {
        var (client, _) = UsageClient(null,
            """{"choices":[{"delta":{"content":"answer"},"finish_reason":"stop"}]}""",
            UsageChunk);

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "go")]);

        Assert.Equal(256, response.Usage?.CachedInputTokenCount);
        Assert.Equal(300, response.Usage?.InputTokenCount);
        Assert.DoesNotContain(response.Messages.SelectMany(m => m.Contents), c => c is UsageContent);
        Assert.Equal("answer", response.Text);
    }

    [Fact]
    public async Task DefaultStreamingRequest_AsksForUsage()
    {
        var (client, body) = UsageClient(null, """{"choices":[{"delta":{"content":"hi"},"finish_reason":"stop"}]}""");

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])) { }

        using var doc = JsonDocument.Parse(body()!);
        Assert.True(doc.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData("false")]
    public async Task StreamUsageFalseExtra_OmitsStreamOptions_AndIsNeverForwarded(object flag)
    {
        var profile = new Profile(
            ModelId: "m",
            Provider: new ProviderSettings("https://api.fireworks.ai/inference/v1"),
            Extras: new Dictionary<string, object?> { ["streamUsage"] = flag, ["top_k"] = 20 });
        var (client, body) = UsageClient(profile, """{"choices":[{"delta":{"content":"hi"},"finish_reason":"stop"}]}""");

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])) { }

        using var doc = JsonDocument.Parse(body()!);
        Assert.False(doc.RootElement.TryGetProperty("stream_options", out _));
        Assert.False(doc.RootElement.TryGetProperty("streamUsage", out _));
        Assert.Equal(20, doc.RootElement.GetProperty("top_k").GetInt32());
    }

    [Fact]
    public async Task StreamUsageTrueExtra_KeepsStreamOptions_AndIsNeverForwarded()
    {
        var profile = new Profile(ModelId: "m", Extras: new Dictionary<string, object?> { ["streamUsage"] = true });
        var (client, body) = UsageClient(profile, """{"choices":[{"delta":{"content":"hi"},"finish_reason":"stop"}]}""");

        await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])) { }

        using var doc = JsonDocument.Parse(body()!);
        Assert.True(doc.RootElement.TryGetProperty("stream_options", out _));
        Assert.False(doc.RootElement.TryGetProperty("streamUsage", out _));
    }

    [Fact]
    public async Task Http400_ThrowsWithStatusAndTruncatedBody_WithoutRetry()
    {
        int attempts = 0;
        string errorBody = """{"error":{"message":"Extra inputs are not permitted, field: 'preserve_thinking'"}}""" + new string(' ', 10) + new string('z', 2000);
        var handler = new DelegatingTestHandler((req, ct) =>
        {
            attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(errorBody, Encoding.UTF8, "application/json")
            });
        });
        var client = new ChatCompletionsClient(new HttpClient(handler), new Profile(ModelId: "m"), maxRetries: 3);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])) { }
        });

        Assert.Equal(1, attempts);
        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Contains("400", ex.Message);
        Assert.Contains("Extra inputs are not permitted", ex.Message);
        Assert.Contains(errorBody[..1000].Trim(), ex.Message);
        Assert.DoesNotContain(errorBody[..1001], ex.Message);
    }

    [Fact]
    public async Task TransientStatusRetriesExhausted_ThrowsWithBody()
    {
        var handler = new DelegatingTestHandler((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"error":"rate limited"}""")
        }));
        var client = new ChatCompletionsClient(new HttpClient(handler), new Profile(ModelId: "m"), maxRetries: 1,
            initialBackoff: TimeSpan.FromMilliseconds(1));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])) { }
        });

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Contains("rate limited", ex.Message);
    }
}
