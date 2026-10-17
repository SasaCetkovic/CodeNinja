using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     Custom <see cref="IChatClient" /> for the Anthropic Messages API, selected by the profile value
///     <c>protocol: "anthropic"</c>. It is the single owner of that wire format, built on <see cref="HttpClient" /> and the
///     in-box SSE parser with no Anthropic SDK. Requests go to <c>&lt;endpoint&gt;/v1/messages</c>, where a blank endpoint is
///     <see cref="BaseUrlVariable" /> or <see cref="DefaultEndpoint" /> (<see cref="ProtocolClientSupport.EffectiveEndpoint" />),
///     and carry the profile's key in <c>x-api-key</c>. It keeps the protocol-client contract: text and reasoning
///     stream as updates, tool calls are emitted complete at the end of the stream, each attempt has a fresh
///     <c>MessageId</c>, call ids are unique in the session, and a request is retried only before its first SSE event.
///     The raw <c>thinking</c> (with its signature) and <c>redacted_thinking</c> blocks travel as one JSON array in
///     <see cref="TextReasoningContent.ProtectedData" /> and are sent back unchanged, to the same origin only and only
///     within the current turn: a signature is bound to the exact prefix, which can change between turns, and dropping an
///     earlier turn's thinking is allowed. Readable reasoning text is never sent.
/// </summary>
public sealed class AnthropicMessagesClient : ProtocolChatClient
{
    /// <summary>The endpoint of an <c>anthropic</c> profile with no <c>provider.endpoint</c> and no <see cref="BaseUrlVariable" />.</summary>
    public const string DefaultEndpoint = "https://api.anthropic.com";

    /// <summary>The variable that replaces <see cref="DefaultEndpoint" /> for an <c>anthropic</c> profile with no endpoint.</summary>
    public const string BaseUrlVariable = "ANTHROPIC_BASE_URL";

    /// <summary>The header that carries the profile's key.</summary>
    private const string _ApiKeyHeader = "x-api-key";

    private const string _VersionHeader = "anthropic-version";

    private const string _ApiVersion = "2023-06-01";

    /// <summary><c>max_tokens</c> when the request sets no <see cref="ChatOptions.MaxOutputTokens" />: room for thinking plus the answer.</summary>
    private const int _DefaultMaxTokens = 32000;

    private const string _MessagesPath = "/v1/messages";

    /// <summary>Anthropic's "overloaded" status, retried like 429 and 500–504 by this client only.</summary>
    private const int _OverloadedStatusCode = 529;

    /// <summary>Schema keywords the API refuses at the top level of a tool's <c>input_schema</c>.</summary>
    private static readonly string[] _topLevelCombinators = ["oneOf", "allOf", "anyOf"];

    private readonly Profile _profile;

    /// <param name="httpClient">The transport; disposed with the client when <paramref name="disposeHttpClient" /> is set.</param>
    /// <param name="profile">The profile; its key, if any, is sent as <c>x-api-key</c>.</param>
    /// <param name="maxRetries">Retries of a network error, 429, 500–504 or 529 before the first SSE event.</param>
    /// <param name="initialBackoff">The first retry's wait, doubled for each further one; 50 ms by default.</param>
    /// <param name="sessionCallIds">The session's tool-call ids, so a reused id is replaced by a new one.</param>
    public AnthropicMessagesClient(
        HttpClient httpClient,
        Profile profile,
        int maxRetries = 3,
        TimeSpan? initialBackoff = null,
        ISet<string>? sessionCallIds = null,
        bool disposeHttpClient = false)
        : base(httpClient, profile, null, maxRetries, initialBackoff, sessionCallIds, disposeHttpClient)
    {
        _profile = profile;
        RequestUri = ResolveRequestUri(profile);

        Metadata = new ChatClientMetadata(Provider, RequestUri.IsAbsoluteUri ? RequestUri : null, ModelId);
    }

    /// <summary>The URL every request is posted to.</summary>
    private Uri RequestUri { get; }

    private protected override ValueTask<PreparedRequest> PrepareRequestAsync(byte[] body, CancellationToken cancellationToken)
    {
        var secret = _profile.ApiKey ?? _profile.Provider?.ApiKey;

        return ValueTask.FromResult(new PreparedRequest(CreateHttpRequestMessage(body, secret), secret));
    }

    /// <summary>429, 500–504, and Anthropic's 529 (overloaded).</summary>
    private protected override bool IsTransient(HttpStatusCode statusCode)
    {
        return ProtocolClientSupport.IsTransientStatusCode(statusCode) || (int)statusCode == _OverloadedStatusCode;
    }

    private protected override ProtocolStreamState CreateStreamState(string? secret)
    {
        return new StreamState(secret);
    }

    private HttpRequestMessage CreateHttpRequestMessage(byte[] body, string? secret)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, RequestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (!string.IsNullOrWhiteSpace(secret))
        {
            request.Headers.TryAddWithoutValidation(_ApiKeyHeader, secret);
        }

        request.Headers.TryAddWithoutValidation(_VersionHeader, _ApiVersion);

        // Header extras last, so a profile can replace any of the headers above.
        ProtocolClientSupport.ApplyHeaderExtras(request, _profile, replace: true);

        request.Content = ProtocolClientSupport.JsonContent(body);

        return request;
    }

    private protected override byte[] BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin)
    {
        var (system, messages) = BuildMessages(chatMessages, origin);
        var body = new JsonObject
        {
            ["model"] = effectiveModelId,
            ["max_tokens"] = options?.MaxOutputTokens ?? _DefaultMaxTokens,
            ["stream"] = true,

            // Automatic prompt caching: the provider places the breakpoint at the end of the cacheable prefix.
            ["cache_control"] = new JsonObject { ["type"] = "ephemeral" }
        };

        if (system.Length > 0)
        {
            body["system"] = system;
        }

        body["messages"] = messages;
        AddTools(body, options);

        // Summarized thinking, so the reasoning stays visible; the models default to omitting it.
        body["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };

        if (!string.IsNullOrWhiteSpace(_profile.ReasoningEffort))
        {
            body["output_config"] = new JsonObject { ["effort"] = _profile.ReasoningEffort };
        }

        AddSampling(body, options);

        // Body extras last: one with the name of a field above replaces it (extras.max_tokens, extras.thinking, …).
        // Header extras and client flags stay out.
        foreach (var (key, value) in ProtocolClientSupport.BodyExtras(_profile))
        {
            if (ProtocolClientSupport.IsSupportedJsonType(value))
            {
                body[key] = JsonFreeForm.ToNode(value, unknownAsText: true);
            }
        }

        return JsonSerializer.SerializeToUtf8Bytes(body, CommonJsonContext.Default.JsonObject);
    }

    /// <summary>The function tools and, when there are any, the tool choice of the tool mode.</summary>
    private static void AddTools(JsonObject body, ChatOptions? options)
    {
        var tools = BuildTools(options);
        if (tools.Count == 0)
        {
            return;
        }

        body["tools"] = tools;
        if (BuildToolChoice(options) is { } toolChoice)
        {
            body["tool_choice"] = toolChoice;
        }
    }

    /// <summary>The temperature, <c>top_p</c> and <c>top_k</c>.</summary>
    private void AddSampling(JsonObject body, ChatOptions? options)
    {
        var temperature = options?.Temperature ?? _profile.Sampling?.Temperature;
        if (temperature.HasValue)
        {
            body["temperature"] = temperature.Value;
        }

        var topP = options?.TopP ?? _profile.Sampling?.TopP;
        if (topP.HasValue)
        {
            body["top_p"] = topP.Value;
        }

        var topK = options?.TopK ?? _profile.Sampling?.TopK;
        if (topK.HasValue)
        {
            body["top_k"] = topK.Value;
        }
    }

    /// <summary>
    ///     The system messages before the first other message become <c>system</c>; everything after becomes
    ///     <c>messages</c> in transcript order, with consecutive messages of one role merged (tool results first) and
    ///     empty text blocks, and messages left without blocks, dropped.
    /// </summary>
    private static RequestMessages BuildMessages(IEnumerable<ChatMessage> chatMessages, string origin)
    {
        var transcript = chatMessages as IReadOnlyList<ChatMessage> ?? chatMessages.ToList();
        var system = new List<string>();
        var turns = new List<Turn>();
        var leadingSystem = true;

        // Thinking goes back for the current turn only: the assistant messages after the last user message.
        var lastUser = LastUserIndex(transcript);
        for (var i = 0; i < transcript.Count; i++)
        {
            var message = transcript[i];
            if (message.Role != ChatRole.System)
            {
                leadingSystem = false;
                turns.Add(BuildTurn(message, i > lastUser, origin));
            }
            else if (leadingSystem)
            {
                system.Add(ProtocolClientSupport.ExtractText(message));
            }
            else
            {
                // A system message later in the transcript cannot change the system prompt; it is user text.
                turns.Add(new Turn("user", [TextBlock(ProtocolClientSupport.ExtractText(message))]));
            }
        }

        return new RequestMessages(string.Join("\n\n", system.Where(t => t.Length > 0)), MergeTurns(turns));
    }

    /// <summary>The index of the last user message; -1 for none.</summary>
    private static int LastUserIndex(IReadOnlyList<ChatMessage> transcript)
    {
        var lastUser = -1;
        for (var i = 0; i < transcript.Count; i++)
        {
            if (transcript[i].Role == ChatRole.User)
            {
                lastUser = i;
            }
        }

        return lastUser;
    }

    /// <summary>
    ///     The turn of a message that is not a system message: an assistant turn, or a user turn for tool results and any
    ///     other role. <paramref name="inCurrentTurn" /> says the message follows the last user message.
    /// </summary>
    private static Turn BuildTurn(ChatMessage message, bool inCurrentTurn, string origin)
    {
        if (message.Role == ChatRole.Assistant)
        {
            return new Turn("assistant", AssistantBlocks(message, inCurrentTurn, origin));
        }

        if (message.Role == ChatRole.Tool)
        {
            return new Turn("user", ToolBlocks(message));
        }

        return new Turn("user", [TextBlock(ProtocolClientSupport.ExtractText(message))]);
    }

    private static List<JsonObject> AssistantBlocks(ChatMessage message, bool inCurrentTurn, string origin)
    {
        var blocks = new List<JsonObject>();

        // The raw thinking blocks first, exactly as received, and only back to the origin that produced them.
        // Readable reasoning text is never sent on its own.
        if (inCurrentTurn && ProtocolClientSupport.HasOrigin(message, origin))
        {
            foreach (var reasoning in message.Contents.OfType<TextReasoningContent>())
            {
                AddThinkingBlocks(blocks, reasoning.ProtectedData);
            }
        }

        blocks.Add(TextBlock(ProtocolClientSupport.ExtractText(message)));

        foreach (var call in message.Contents.OfType<FunctionCallContent>())
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = WireId(call.CallId),
                ["name"] = call.Name,
                ["input"] = InputObject(call)
            });
        }

        return blocks;
    }

    private static List<JsonObject> ToolBlocks(ChatMessage message)
    {
        var blocks = message.Contents.OfType<FunctionResultContent>()
            .Select(result => new JsonObject
            {
                ["type"] = "tool_result",
                ["tool_use_id"] = WireId(result.CallId),
                ["content"] = ProtocolClientSupport.ToolResultText(result)
            })
            .ToList();

        // A tool message without results has no call to answer; its text still reaches the model.
        if (blocks.Count == 0)
        {
            blocks.Add(TextBlock(ProtocolClientSupport.ExtractText(message)));
        }

        return blocks;
    }

    /// <summary>
    ///     The <c>messages</c> array: consecutive turns of one role merged into one message, empty text blocks dropped, and
    ///     a turn left without blocks dropped.
    /// </summary>
    private static JsonArray MergeTurns(List<Turn> turns)
    {
        var messages = new JsonArray();
        string? role = null;
        var merged = new List<JsonObject>();
        foreach (var (turnRole, blocks) in turns)
        {
            var kept = blocks.Where(b => !IsEmptyText(b)).ToList();
            if (kept.Count == 0)
            {
                continue;
            }

            if (turnRole != role)
            {
                AddMessage(messages, role, merged);
                role = turnRole;
                merged = [];
            }

            merged.AddRange(kept);
        }

        AddMessage(messages, role, merged);

        return messages;
    }

    /// <summary>Adds the message of <paramref name="role" /> with <paramref name="blocks" />; nothing for no role or no blocks.</summary>
    private static void AddMessage(JsonArray messages, string? role, List<JsonObject> blocks)
    {
        if (role == null || blocks.Count == 0)
        {
            return;
        }

        // Tool results lead their user message, as the API requires.
        var content = new JsonArray();
        foreach (var block in blocks.Where(IsToolResult).Concat(blocks.Where(b => !IsToolResult(b))))
        {
            content.Add((JsonNode)block);
        }

        messages.Add((JsonNode)new JsonObject { ["role"] = role, ["content"] = content });
    }

    /// <summary>
    ///     A call id as the API accepts it (<c>^[a-zA-Z0-9_-]+$</c>): unchanged when it already matches, else each other
    ///     character replaced by <c>_</c> plus a short hash of the original, so ids from another provider (Kimi's
    ///     <c>functions.Read:0</c>) stay distinct and map the same way on every request, for the call and its result alike.
    /// </summary>
    private static string WireId(string callId)
    {
        if (ProtocolClientSupport.IsValidId(callId))
        {
            return callId;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(callId)))[..8];

        return ProtocolClientSupport.ReplaceInvalidIdChars(callId) + "_" + hash;
    }

    private static JsonObject TextBlock(string text)
    {
        return new JsonObject { ["type"] = "text", ["text"] = text };
    }

    /// <summary>A text block with no visible text, which the API rejects.</summary>
    private static bool IsEmptyText(JsonObject block)
    {
        return block["type"]?.GetValue<string>() == "text" && string.IsNullOrWhiteSpace(block["text"]?.GetValue<string>());
    }

    private static bool IsToolResult(JsonObject block)
    {
        return block["type"]?.GetValue<string>() == "tool_result";
    }

    /// <summary>A call's arguments as the JSON object <c>tool_use.input</c> must be; <c>{}</c> when they are not one.</summary>
    private static JsonObject InputObject(FunctionCallContent call)
    {
        try
        {
            if (JsonNode.Parse(ProtocolClientSupport.ArgumentsJson(call)) is JsonObject input)
            {
                return input;
            }
        }
        catch (JsonException)
        {
            // Arguments that never parsed have no object to send.
        }

        return new JsonObject();
    }

    /// <summary>
    ///     Puts each <c>thinking</c> and <c>redacted_thinking</c> block of <paramref name="protectedData" /> (the JSON array
    ///     this client emitted) into <paramref name="blocks" /> with its value unchanged. Data that is not such an array is
    ///     left out.
    /// </summary>
    private static void AddThinkingBlocks(List<JsonObject> blocks, string? protectedData)
    {
        if (string.IsNullOrWhiteSpace(protectedData))
        {
            return;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(protectedData);
        }
        catch (JsonException)
        {
            return;
        }

        if (parsed is not JsonArray items)
        {
            return;
        }

        foreach (var item in items)
        {
            if (item is JsonObject block && block["type"] is JsonValue type && type.TryGetValue<string>(out var name) &&
                name is "thinking" or "redacted_thinking")
            {
                blocks.Add((JsonObject)block.DeepClone());
            }
        }
    }

    private static JsonArray BuildTools(ChatOptions? options)
    {
        var tools = new JsonArray();

        if (options?.Tools == null)
        {
            return tools;
        }

        foreach (var tool in options.Tools)
        {
            if (tool is AIFunction function)
            {
                tools.Add((JsonNode)new JsonObject
                {
                    ["name"] = function.Name,
                    ["description"] = function.Description,
                    ["input_schema"] = InputSchema(function.JsonSchema)
                });
            }
        }

        return tools;
    }

    /// <summary>
    ///     A function's JSON schema without the top-level <c>oneOf</c>, <c>allOf</c> and <c>anyOf</c> the API rejects there
    ///     (for example <c>Symbols</c>' "exactly one of"). The tool still validates its arguments against the whole
    ///     schema at the choke point, and the same schema always gives the same bytes.
    /// </summary>
    private static JsonNode? InputSchema(JsonElement schema)
    {
        var node = JsonSerializer.SerializeToNode(schema, CommonJsonContext.Default.JsonElement);
        if (node is JsonObject root)
        {
            foreach (var combinator in _topLevelCombinators)
            {
                root.Remove(combinator);
            }
        }

        return node;
    }

    /// <summary>The <c>tool_choice</c> for the tool mode; null for auto, the API's default.</summary>
    private static JsonObject? BuildToolChoice(ChatOptions? options)
    {
        return options?.ToolMode switch
        {
            NoneChatToolMode => new JsonObject { ["type"] = "none" },
            RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } =>
                new JsonObject { ["type"] = "tool", ["name"] = name },
            RequiredChatToolMode => new JsonObject { ["type"] = "any" },
            _ => null
        };
    }

    private static Uri ResolveRequestUri(Profile profile)
    {
        var endpoint = ProtocolClientSupport.EffectiveEndpoint(profile);
        var trimmed = (string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim()).TrimEnd('/');

        return trimmed.EndsWith(_MessagesPath, StringComparison.OrdinalIgnoreCase)
            ? new Uri(trimmed, UriKind.RelativeOrAbsolute)
            : new Uri(trimmed + _MessagesPath, UriKind.RelativeOrAbsolute);
    }

    /// <summary>A <c>thinking</c> or <c>redacted_thinking</c> block as it arrived: its start, plus the deltas of a thinking block.</summary>
    private sealed class CapturedBlock(JsonObject start)
    {
        public StringBuilder Thinking { get; } = new();

        public StringBuilder Signature { get; } = new();

        /// <summary>The block with its streamed text and signature appended to the start's values.</summary>
        public JsonObject ToJson()
        {
            var block = (JsonObject)start.DeepClone();
            Append(block, "thinking", Thinking);
            Append(block, "signature", Signature);

            return block;
        }

        private static void Append(JsonObject block, string name, StringBuilder streamed)
        {
            if (streamed.Length == 0)
            {
                return;
            }

            var initial = block[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;
            block[name] = initial + streamed;
        }
    }

    /// <summary>
    ///     Reads Messages events: text and thinking deltas stream as they arrive, thinking blocks and tool inputs are
    ///     captured, and <c>message_stop</c> is the terminal event that ends the read.
    /// </summary>
    private sealed class StreamState(string? secret) : ProtocolStreamState(secret)
    {
        /// <summary>Every <c>thinking</c> and <c>redacted_thinking</c> block, in the order they started.</summary>
        private readonly List<CapturedBlock> _thinkingBlocks = [];

        private readonly Dictionary<int, CapturedBlock> _thinkingByIndex = new();
        private readonly Dictionary<int, string> _toolInputAtStart = new();
        private readonly HashSet<int> _toolInputStreamed = [];
        private long? _cacheCreationTokens;
        private long? _cacheReadTokens;
        private ChatFinishReason? _finishReason;
        private long? _inputTokens;
        private long? _outputTokens;
        private bool _sawUsage;
        private string? _stopReason;
        private long? _thinkingTokens;

        public override string UnterminatedMessage => "SSE stream ended without a terminal event (message_stop).";

        /// <summary>Every thinking block, as it arrived, in one opaque JSON array.</summary>
        public override string? ProtectedReasoning => _thinkingBlocks.Count > 0
            ? new JsonArray(_thinkingBlocks.Select(b => (JsonNode?)b.ToJson()).ToArray()).ToJsonString()
            : null;

        /// <summary>
        ///     The usage the stream reported: input counts the uncached, cache-write and cache-read tokens, cached is the
        ///     cache reads, and total is input plus output.
        /// </summary>
        public override UsageDetails? Usage
        {
            get
            {
                if (!_sawUsage)
                {
                    return null;
                }

                long? input = _inputTokens is null && _cacheCreationTokens is null && _cacheReadTokens is null
                    ? null
                    : (_inputTokens ?? 0) + (_cacheCreationTokens ?? 0) + (_cacheReadTokens ?? 0);

                return new UsageDetails
                {
                    InputTokenCount = input,
                    CachedInputTokenCount = _cacheReadTokens,
                    OutputTokenCount = _outputTokens,
                    ReasoningTokenCount = _thinkingTokens,
                    TotalTokenCount = input is null && _outputTokens is null ? null : (input ?? 0) + (_outputTokens ?? 0)
                };
            }
        }

        /// <summary><c>message_stop</c> yields the finish reason and ends the read.</summary>
        public override StreamStep Handle(SseEvent item)
        {
            var content = Read(item);

            return Terminal ? new StreamStep(null, _finishReason, Stop: true) : StreamStep.Of(content);
        }

        /// <exception cref="TurnFailureException">The event is an error, ends the message for an unknown reason, or is not JSON.</exception>
        private AIContent? Read(SseEvent item)
        {
            if (item.IsBlank)
            {
                return null;
            }

            var root = JsonOf(item).RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            switch (Text(root, "type") ?? item.EventType)
            {
                case "message_start":
                    StartMessage(root);

                    return null;

                case "content_block_start":
                    return StartBlock(root);

                case "content_block_delta":
                    return Delta(root);

                case "content_block_stop":
                    StopBlock(root);

                    return null;

                case "message_delta":
                    ReadMessageDelta(root);

                    return null;

                case "message_stop":
                    StopMessage();

                    return null;

                case "error":
                    throw StreamError(root);

                default:
                    // ping, and events a later API version adds.
                    return null;
            }
        }

        private void StartMessage(JsonElement root)
        {
            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                ReadUsage(message);
            }
        }

        private void ReadMessageDelta(JsonElement root)
        {
            if (root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object &&
                Text(delta, "stop_reason") is { } stopReason)
            {
                _stopReason = stopReason;
            }

            ReadUsage(root);
        }

        /// <summary>The finish reason of the stop reason read before; an unknown stop reason fails the turn.</summary>
        private void StopMessage()
        {
            _finishReason = _stopReason switch
            {
                "tool_use" => ChatFinishReason.ToolCalls,
                "end_turn" or "stop_sequence" => Calls.HasCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop,
                "max_tokens" or "model_context_window_exceeded" => ChatFinishReason.Length,
                "refusal" => ChatFinishReason.ContentFilter,
                _ => throw new TurnFailureException($"Anthropic stream ended with stop reason {Clean(_stopReason) ?? "none"}.")
            };

            Terminal = true;
        }

        private TurnFailureException StreamError(JsonElement root)
        {
            // The error fields are under "error", or on the event itself.
            var error = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;

            return new TurnFailureException($"Anthropic stream error: {DescribeError(error)}");
        }

        private AIContent? StartBlock(JsonElement root)
        {
            var index = Index(root);
            if (!root.TryGetProperty("content_block", out var block) || block.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            switch (Text(block, "type"))
            {
                case "text":
                    return TextOf(Text(block, "text"));

                case "thinking":
                    var thinking = new CapturedBlock((JsonObject)JsonNode.Parse(block.GetRawText())!);
                    _thinkingBlocks.Add(thinking);
                    _thinkingByIndex[index] = thinking;

                    // An empty reasoning update starts the loop's thinking timer before any text arrives.
                    return new TextReasoningContent(string.Empty);

                case "redacted_thinking":
                    // Kept as raw JSON, so the block goes back to the provider with every value unchanged.
                    _thinkingBlocks.Add(new CapturedBlock((JsonObject)JsonNode.Parse(block.GetRawText())!));

                    return null;

                case "tool_use":
                    Calls.AddDelta(index, Text(block, "id"), Text(block, "name"), null);

                    // The input normally streams as input_json_delta; a start that already holds it is the fallback.
                    if (block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object && input.EnumerateObject().Any())
                    {
                        _toolInputAtStart[index] = input.GetRawText();
                    }

                    return null;

                default:
                    return null;
            }
        }

        private AIContent? Delta(JsonElement root)
        {
            var index = Index(root);
            if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            switch (Text(delta, "type"))
            {
                case "text_delta":
                    return TextOf(Text(delta, "text"));

                case "thinking_delta":
                    return AppendThinking(index, Text(delta, "thinking"));

                case "signature_delta":
                    AppendSignature(index, delta);

                    return null;

                case "input_json_delta":
                    AddInputFragment(index, Text(delta, "partial_json"));

                    return null;

                default:
                    return null;
            }
        }

        /// <summary>Appends to the captured thinking block of <paramref name="index" />, if any, and streams the text.</summary>
        private TextReasoningContent? AppendThinking(int index, string? thinking)
        {
            if (_thinkingByIndex.TryGetValue(index, out var block))
            {
                block.Thinking.Append(thinking);
            }

            return ReasoningOf(thinking);
        }

        private void AppendSignature(int index, JsonElement delta)
        {
            if (_thinkingByIndex.TryGetValue(index, out var block))
            {
                block.Signature.Append(Text(delta, "signature"));
            }
        }

        private void AddInputFragment(int index, string? fragment)
        {
            if (!string.IsNullOrEmpty(fragment))
            {
                _toolInputStreamed.Add(index);
            }

            Calls.AddDelta(index, null, null, fragment);
        }

        private void StopBlock(JsonElement root)
        {
            var index = Index(root);
            if (_toolInputAtStart.TryGetValue(index, out var input) && !_toolInputStreamed.Contains(index))
            {
                Calls.AddDelta(index, null, null, input);
            }
        }

        /// <summary>Reads the <c>usage</c> of <paramref name="parent" />; each count it has replaces the one read before.</summary>
        private void ReadUsage(JsonElement parent)
        {
            if (!parent.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            _sawUsage = true;
            _inputTokens = Number(usage, "input_tokens") ?? _inputTokens;
            _cacheCreationTokens = Number(usage, "cache_creation_input_tokens") ?? _cacheCreationTokens;
            _cacheReadTokens = Number(usage, "cache_read_input_tokens") ?? _cacheReadTokens;
            _outputTokens = Number(usage, "output_tokens") ?? _outputTokens;
            if (usage.TryGetProperty("output_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                _thinkingTokens = Number(details, "thinking_tokens") ?? _thinkingTokens;
            }
        }

        /// <summary><c>&lt;type&gt;: &lt;message&gt;</c>, with whichever of the two the error names.</summary>
        private string DescribeError(JsonElement error)
        {
            // The error event's own type is not a kind of error.
            var type = Text(error, "type") is { } t && t != "error" ? Clean(t) : null;

            return Describe(type, Clean(Text(error, "message")));
        }

        private static int Index(JsonElement root)
        {
            return Number(root, "index") is long index and >= 0 and <= int.MaxValue ? (int)index : 0;
        }
    }

    /// <summary>A request's <c>system</c> text and its <c>messages</c>.</summary>
    private sealed record RequestMessages(string System, JsonArray Messages);

    /// <summary>One message's role and content blocks, before consecutive turns of one role are merged.</summary>
    private sealed record Turn(string Role, List<JsonObject> Blocks);
}
