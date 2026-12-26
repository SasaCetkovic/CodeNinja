using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

public sealed partial class AnthropicMessagesClient : ProtocolChatClient
{
    public const string DefaultEndpoint = "https://api.anthropic.com";

    public const string BaseUrlVariable = "ANTHROPIC_BASE_URL";

    private const string _ApiKeyHeader = "x-api-key";

    private const string _VersionHeader = "anthropic-version";

    private const string _ApiVersion = "2023-06-01";

    // The limit must cover both thinking and the answer.
    private const int _DefaultMaxTokens = 32000;

    private const string _MessagesPath = "/v1/messages";

    private const int _OverloadedStatusCode = 529;

    // Anthropic can report the equivalent of HTTP 429, 500, 504 or 529 inside a successful stream.
    private static readonly HashSet<string> _transientErrorTypes =
        new(["rate_limit_error", "api_error", "timeout_error", "overloaded_error"], StringComparer.Ordinal);

    /// <summary>Schema keywords the API refuses at the top level of a tool's <c>input_schema</c>.</summary>
    private static readonly string[] _topLevelCombinators = ["oneOf", "allOf", "anyOf"];

    private readonly Profile _profile;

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

    private Uri RequestUri { get; }

    private protected override ValueTask<PreparedRequest> PrepareRequestAsync(byte[] body, CancellationToken cancellationToken)
    {
        var secret = _profile.ApiKey;

        return ValueTask.FromResult(new PreparedRequest(CreateHttpRequestMessage(body, secret), secret));
    }

    private protected override bool IsTransient(HttpStatusCode statusCode)
    {
        return ProtocolClientSupport.IsTransientStatusCode(statusCode) || (int)statusCode == _OverloadedStatusCode;
    }

    private protected override bool IsTransientFirstEvent(SseEvent item)
    {
        return StreamState.IsTransientError(item);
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

    private protected override string EffortField => "output_config";

    private protected override byte[] BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin)
    {
        var (system, messages) = BuildMessages(chatMessages, origin);
        var body = new AnthropicRequest
        {
            Model = effectiveModelId,
            MaxTokens = options?.MaxOutputTokens ?? _DefaultMaxTokens,
            Stream = true,

            // Automatic prompt caching: the provider places the breakpoint at the end of the cacheable prefix.
            CacheControl = new AnthropicCacheControl("ephemeral"),
            System = system.Length > 0 ? system : null,
            Messages = messages,

            // Summarized thinking, so the reasoning stays visible; the models default to omitting it.
            Thinking = new AnthropicThinking("adaptive", "summarized"),
            OutputConfig = SelectedEffort is { } effort ? new AnthropicOutputConfig(effort) : null
        };

        AddTools(body, options);
        AddSampling(body, options);

        // Apply extras last so profiles can override defaults such as max_tokens and thinking.
        foreach (var (key, value) in ProtocolClientSupport.BodyExtras(_profile))
        {
            body.ClearDeclaredProperty(key);
            (body.Extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[key] = value;
        }

        return JsonSerializer.SerializeToUtf8Bytes(body, ProvidersJsonContext.Default.AnthropicRequest);
    }

    private static void AddTools(AnthropicRequest body, ChatOptions? options)
    {
        var tools = BuildTools(options);
        if (tools.Count == 0)
        {
            return;
        }

        body.Tools = tools;
        body.ToolChoice = BuildToolChoice(options);
    }

    private void AddSampling(AnthropicRequest body, ChatOptions? options)
    {
        var temperature = options?.Temperature ?? _profile.Sampling?.Temperature;
        if (temperature.HasValue)
        {
            body.Temperature = temperature.Value;
        }

        var topP = options?.TopP ?? _profile.Sampling?.TopP;
        if (topP.HasValue)
        {
            body.TopP = topP.Value;
        }

        var topK = options?.TopK ?? _profile.Sampling?.TopK;
        if (topK.HasValue)
        {
            body.TopK = topK.Value;
        }
    }

    private static RequestMessages BuildMessages(IEnumerable<ChatMessage> chatMessages, string origin)
    {
        var transcript = chatMessages as IReadOnlyList<ChatMessage> ?? chatMessages.ToList();
        var system = new List<string>();
        var turns = new List<Turn>();
        var leadingSystem = true;

        // The signed prefix can change between turns. Anthropic allows us to omit earlier turns' thinking.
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

    private static int LastUserIndex(IReadOnlyList<ChatMessage> transcript)
    {
        var lastUser = -1;
        for (var i = 0; i < transcript.Count; i++)
        {
            // Runtime metadata travels after tool results, not at a new prompt boundary. Keep signed thinking.
            if (transcript[i].Role == ChatRole.User && transcript[i].AdditionalProperties?.ContainsKey(ProtocolClientSupport.RuntimeUsageKey) != true)
            {
                lastUser = i;
            }
        }

        return lastUser;
    }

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

    private static List<AnthropicMessage> MergeTurns(List<Turn> turns)
    {
        var messages = new List<AnthropicMessage>();
        string? role = null;
        var merged = new List<AnthropicContentBlock>();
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

    private static void AddMessage(List<AnthropicMessage> messages, string? role, List<AnthropicContentBlock> blocks)
    {
        if (role == null || blocks.Count == 0)
        {
            return;
        }

        // Tool results lead their user message, as the API requires.
        var content = blocks.Where(IsToolResult).Concat(blocks.Where(b => !IsToolResult(b))).ToList();

        messages.Add(new AnthropicMessage(role, content));
    }

    /// <summary>A text block with no visible text, which the API rejects.</summary>
    private static bool IsEmptyText(AnthropicContentBlock block)
    {
        return block is AnthropicTextBlock text && string.IsNullOrWhiteSpace(text.Text);
    }

    private static bool IsToolResult(AnthropicContentBlock block)
    {
        return block is AnthropicToolResultBlock;
    }

    private static List<AnthropicTool> BuildTools(ChatOptions? options)
    {
        var tools = new List<AnthropicTool>();

        if (options?.Tools == null)
        {
            return tools;
        }

        foreach (var tool in options.Tools)
        {
            if (tool is AIFunction function)
            {
                tools.Add(new AnthropicTool(function.Name, function.Description, InputSchema(function.JsonSchema)));
            }
        }

        return tools;
    }

    // Only the wire schema can omit the unsupported combinators. Tools still validate against the full schema.
    private static JsonElement InputSchema(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return schema;
        }

        var hasCombinator = false;
        foreach (var combinator in _topLevelCombinators)
        {
            if (schema.TryGetProperty(combinator, out _))
            {
                hasCombinator = true;
                break;
            }
        }

        if (!hasCombinator)
        {
            return schema;
        }

        var filtered = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in schema.EnumerateObject())
        {
            if (!_topLevelCombinators.Contains(property.Name, StringComparer.Ordinal))
            {
                filtered[property.Name] = property.Value;
            }
        }

        return JsonValues.FromObject(filtered);
    }

    // Anthropic defaults to auto when tool_choice is omitted.
    private static AnthropicToolChoice? BuildToolChoice(ChatOptions? options)
    {
        return options?.ToolMode switch
        {
            NoneChatToolMode => new AnthropicToolChoice("none"),
            RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } =>
                new AnthropicToolChoice("tool", name),
            RequiredChatToolMode => new AnthropicToolChoice("any"),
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

    private sealed class StreamState(string? secret) : ProtocolStreamState(secret)
    {
        private readonly List<StreamedBlock> _blocks = [];

        private readonly Dictionary<int, StreamedText> _textByIndex = new();
        private readonly Dictionary<int, CapturedBlock> _thinkingByIndex = new();
        private readonly Dictionary<int, string> _toolInputAtStart = new();
        private readonly HashSet<int> _toolInputStreamed = [];
        private long? _cacheReadTokens;
        private ChatFinishReason? _finishReason;
        private long? _inputTokens;
        private long? _outputTokens;
        private bool _sawUsage;
        private string? _stopReason;
        private long? _thinkingTokens;

        public override string UnterminatedMessage => "SSE stream ended without a terminal event (message_stop).";

        // Without thinking there is no signature to preserve, so the stubs aren't needed.
        public override string? ProtectedReasoning => _blocks.Any(b => b is CapturedBlock)
            ? JsonSerializer.Serialize(_blocks.Select(b => b.ToEntry()).ToList(), ProvidersJsonContext.Default.ListAnthropicRecordedEntry)
            : null;

        // Leave malformed events to Handle so a retry doesn't hide the parse error.
        public static bool IsTransientError(SseEvent item)
        {
            if (item.IsBlank)
            {
                return false;
            }

            try
            {
                var root = item.Json().RootElement;
                if (root.ValueKind != JsonValueKind.Object || (Text(root, "type") ?? item.EventType) != "error")
                {
                    return false;
                }

                return Text(ErrorOf(root), "type") is { } type && _transientErrorTypes.Contains(type);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        // Anthropic's input_tokens excludes cache reads and writes; MEAI's input count includes both.
        public override UsageDetails? Usage
        {
            get
            {
                if (!_sawUsage)
                {
                    return null;
                }

                var totalInput = _inputTokens + (decimal)(CacheWriteTokens ?? 0) + (_cacheReadTokens ?? 0);
                long? input = totalInput is >= 0 and <= long.MaxValue && _cacheReadTokens is not < 0 && CacheWriteTokens is not < 0 && _inputTokens is not < 0
                    ? (long)totalInput.Value
                    : null;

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

        public override StreamStep Handle(SseEvent item)
        {
            var content = Read(item);

            return Terminal ? new StreamStep(null, _finishReason, Stop: true) : StreamStep.Of(content);
        }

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
                    ReadUsage(root);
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
            return new TurnFailureException($"Anthropic stream error: {DescribeError(ErrorOf(root))}");
        }

        private static JsonElement ErrorOf(JsonElement root)
        {
            return root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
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
                    var text = new StreamedText();
                    _blocks.Add(text);
                    _textByIndex[index] = text;

                    return AppendText(index, Text(block, "text"));

                case "thinking":
                    var thinking = new CapturedBlock(CopyFields(block));
                    _blocks.Add(thinking);
                    _thinkingByIndex[index] = thinking;

                    // An empty reasoning update starts the loop's thinking timer before any text arrives.
                    return new TextReasoningContent(string.Empty);

                case "redacted_thinking":
                    // Kept as raw JSON fields, so the block goes back to the provider with every value unchanged.
                    _blocks.Add(new CapturedBlock(CopyFields(block)));

                    return null;

                case "tool_use":
                    _blocks.Add(new StreamedToolUse());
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
                    return AppendText(index, Text(delta, "text"));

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

        // Replay needs every streamed character counted, even if a text delta arrived without a block start.
        private TextContent? AppendText(int index, string? text)
        {
            if (!_textByIndex.TryGetValue(index, out var stub))
            {
                stub = new StreamedText();
                _blocks.Add(stub);
                _textByIndex[index] = stub;
            }

            stub.Length += text?.Length ?? 0;

            return TextOf(text);
        }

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

        // Usage counts are cumulative, and later events can omit fields reported at message_start.
        private void ReadUsage(JsonElement parent)
        {
            if (!parent.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            _sawUsage = true;
            _inputTokens = Number(usage, "input_tokens") ?? _inputTokens;
            ReadBilling(usage);
            _cacheReadTokens = Number(usage, "cache_read_input_tokens") ?? _cacheReadTokens;
            _outputTokens = Number(usage, "output_tokens") ?? _outputTokens;
            if (usage.TryGetProperty("output_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                _thinkingTokens = Number(details, "thinking_tokens") ?? _thinkingTokens;
            }
        }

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

    private sealed record RequestMessages(string System, List<AnthropicMessage> Messages);

    private sealed record Turn(string Role, List<AnthropicContentBlock> Blocks);
}
