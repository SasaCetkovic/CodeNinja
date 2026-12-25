using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     Custom <see cref="IChatClient" /> for the Anthropic Messages API, selected by the profile value
///     <c>protocol: "anthropic"</c>. It is the single owner of that wire format, built on <see cref="HttpClient" /> and the
///     in-box SSE parser with no Anthropic SDK. Requests go to <c>&lt;endpoint&gt;/v1/messages</c>, where a blank endpoint is
///     <see cref="BaseUrlVariable" /> or <see cref="DefaultEndpoint" /> (<see cref="ProtocolClientSupport.EffectiveEndpoint" />),
///     and carry the profile's key in <c>x-api-key</c>. It keeps the protocol-client contract: text and reasoning
///     stream as updates, tool calls are emitted complete at the end of the stream, each attempt has a fresh
///     <c>MessageId</c>, call ids are unique in the session, and a request is retried only before its first SSE event
///     (an <c>error</c> event of a transient type as the first event counts as a transient status).
///     The raw <c>thinking</c> (with its signature) and <c>redacted_thinking</c> blocks travel as one JSON array in
///     <see cref="TextReasoningContent.ProtectedData" />, with stubs that record where the text and tool_use blocks came,
///     and are sent back unchanged and in that order, to the same origin only and only within the current turn: a
///     signature is bound to the exact prefix, which can change between turns, and dropping an earlier turn's thinking is
///     allowed. Readable reasoning text is never sent.
/// </summary>
public sealed partial class AnthropicMessagesClient : ProtocolChatClient
{
    /// <summary>The endpoint of an <c>anthropic</c> profile with no <c>endpoint</c> and no <see cref="BaseUrlVariable" />.</summary>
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

    /// <summary>
    ///     The <c>error</c> event types retried as a stream's first event: the types Anthropic uses for 429, 500, 504 and
    ///     529, all statuses <see cref="IsTransient" /> already retries.
    /// </summary>
    private static readonly HashSet<string> _transientErrorTypes =
        new(["rate_limit_error", "api_error", "timeout_error", "overloaded_error"], StringComparer.Ordinal);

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
        var secret = _profile.ApiKey;

        return ValueTask.FromResult(new PreparedRequest(CreateHttpRequestMessage(body, secret), secret));
    }

    /// <summary>429, 500–504, and Anthropic's 529 (overloaded).</summary>
    private protected override bool IsTransient(HttpStatusCode statusCode)
    {
        return ProtocolClientSupport.IsTransientStatusCode(statusCode) || (int)statusCode == _OverloadedStatusCode;
    }

    /// <summary>An <c>error</c> event whose type is in <see cref="_transientErrorTypes" />.</summary>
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

        // Body extras last: one with the name of a field above replaces it (extras.max_tokens, extras.thinking, …).
        // Header extras and client flags stay out.
        foreach (var (key, value) in ProtocolClientSupport.BodyExtras(_profile))
        {
            body.ClearDeclaredProperty(key);
            (body.Extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[key] = value;
        }

        return JsonSerializer.SerializeToUtf8Bytes(body, ProvidersJsonContext.Default.AnthropicRequest);
    }

    /// <summary>The function tools and, when there are any, the tool choice of the tool mode.</summary>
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

    /// <summary>The temperature, <c>top_p</c> and <c>top_k</c>.</summary>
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

    /// <summary>
    ///     The <c>messages</c> list: consecutive turns of one role merged into one message, empty text blocks dropped, and
    ///     a turn left without blocks dropped.
    /// </summary>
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

    /// <summary>Adds the message of <paramref name="role" /> with <paramref name="blocks" />; nothing for no role or no blocks.</summary>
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

    /// <summary>
    ///     A function's JSON schema without the top-level <c>oneOf</c>, <c>allOf</c> and <c>anyOf</c> the API rejects there
    ///     (for example <c>Symbols</c>' "exactly one of"). The tool still validates its arguments against the whole
    ///     schema at the choke point, and the same schema always gives the same bytes.
    /// </summary>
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

    /// <summary>The <c>tool_choice</c> for the tool mode; null for auto, the API's default.</summary>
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

    /// <summary>
    ///     Reads Messages events: text and thinking deltas stream as they arrive, thinking blocks and tool inputs are
    ///     captured, every text, thinking and tool_use block is recorded in arrival order (thinking verbatim, text and
    ///     tool_use as stubs), and <c>message_stop</c> is the terminal event that ends the read.
    /// </summary>
    private sealed class StreamState(string? secret) : ProtocolStreamState(secret)
    {
        /// <summary>Every text, <c>thinking</c>, <c>redacted_thinking</c> and tool_use block, in the order they started.</summary>
        private readonly List<StreamedBlock> _blocks = [];

        private readonly Dictionary<int, StreamedText> _textByIndex = new();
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

        /// <summary>
        ///     Every recorded block in one opaque JSON array: the thinking blocks as they arrived and the text and tool_use
        ///     stubs. Null without a thinking block, when no signature is at stake.
        /// </summary>
        public override string? ProtectedReasoning => _blocks.Any(b => b is CapturedBlock)
            ? JsonSerializer.Serialize(_blocks.Select(b => b.ToEntry()).ToList(), ProvidersJsonContext.Default.ListAnthropicRecordedEntry)
            : null;

        /// <summary>
        ///     Whether <paramref name="item" /> is an <c>error</c> event (read as <see cref="Read" /> reads it) whose type is
        ///     transient. Data that is not JSON is not: <see cref="Handle" /> reports it.
        /// </summary>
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
            return new TurnFailureException($"Anthropic stream error: {DescribeError(ErrorOf(root))}");
        }

        /// <summary>The error fields of an <c>error</c> event: under <c>error</c>, or on the event itself.</summary>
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

        /// <summary>
        ///     Counts <paramref name="text" /> in the text stub of <paramref name="index" /> and streams it. A delta for a block
        ///     that never started as text gets a stub here, so every streamed char is counted.
        /// </summary>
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
    private sealed record RequestMessages(string System, List<AnthropicMessage> Messages);

    /// <summary>One message's role and content blocks, before consecutive turns of one role are merged.</summary>
    private sealed record Turn(string Role, List<AnthropicContentBlock> Blocks);
}
