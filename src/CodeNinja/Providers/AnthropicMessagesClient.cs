using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     Custom <see cref="IChatClient" /> for the Anthropic Messages API, selected by the profile value
///     <c>protocol: "anthropic"</c>. It is the single owner of that wire format, built on <see cref="HttpClient" /> and the
///     in-box SSE parser with no Anthropic SDK. Requests go to <c>&lt;endpoint&gt;/v1/messages</c>, where a blank endpoint is
///     <see cref="BaseUrlVariable" /> or <see cref="DefaultEndpoint" /> (<see cref="ProtocolClientSupport.EffectiveEndpoint" />),
///     and carry the profile's key in <c>x-api-key</c>. It keeps the protocol-client contract (AD-4): text and reasoning
///     stream as updates, tool calls are emitted complete at the end of the stream, each attempt has a fresh
///     <c>MessageId</c>, call ids are unique in the session, and a request is retried only before its first SSE event.
///     The raw <c>thinking</c> (with its signature) and <c>redacted_thinking</c> blocks travel as one JSON array in
///     <see cref="TextReasoningContent.ProtectedData" /> and are sent back unchanged, to the same origin only (AD-3) and only
///     within the current turn: a signature is bound to the exact prefix, which can change between turns, and dropping an
///     earlier turn's thinking is allowed. Readable reasoning text is never sent.
/// </summary>
public sealed class AnthropicMessagesClient : IChatClient
{
    /// <summary>The endpoint of an <c>anthropic</c> profile with no <c>provider.endpoint</c> and no <see cref="BaseUrlVariable" />.</summary>
    public const string DefaultEndpoint = "https://api.anthropic.com";

    /// <summary>The variable that replaces <see cref="DefaultEndpoint" /> for an <c>anthropic</c> profile with no endpoint.</summary>
    public const string BaseUrlVariable = "ANTHROPIC_BASE_URL";

    /// <summary>The header that carries the profile's key.</summary>
    public const string ApiKeyHeader = "x-api-key";

    public const string VersionHeader = "anthropic-version";

    public const string ApiVersion = "2023-06-01";

    /// <summary><c>max_tokens</c> when the request sets no <see cref="ChatOptions.MaxOutputTokens" />: room for thinking plus the answer.</summary>
    public const int DefaultMaxTokens = 32000;

    private const string MessagesPath = "/v1/messages";

    /// <summary>Schema keywords the API refuses at the top level of a tool's <c>input_schema</c>.</summary>
    private static readonly string[] TopLevelCombinators = ["oneOf", "allOf", "anyOf"];

    private static readonly Regex ValidId = new("^[a-zA-Z0-9_-]+$", RegexOptions.Compiled);
    private static readonly Regex InvalidIdChar = new("[^a-zA-Z0-9_-]", RegexOptions.Compiled);

    /// <summary>Anthropic's "overloaded" status, retried like 429 and 500–504 by this client only.</summary>
    private const int OverloadedStatusCode = 529;

    private readonly bool _disposeHttpClient;
    private readonly HttpClient _httpClient;
    private readonly TimeSpan _initialBackoff;
    private readonly int _maxRetries;
    private readonly string _originProvider;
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
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        Provider = ProtocolClientSupport.ResolveProvider(profile, null);
        _originProvider = ProtocolClientSupport.ResolveOriginProvider(profile, Provider);
        ModelId = profile.ModelId ?? "default";
        Protocol = ProtocolClientSupport.ProtocolOf(profile);
        RequestUri = ResolveRequestUri(profile);
        _maxRetries = maxRetries >= 0 ? maxRetries : 3;
        _initialBackoff = initialBackoff ?? TimeSpan.FromMilliseconds(50);
        SessionCallIds = sessionCallIds ?? new HashSet<string>(StringComparer.Ordinal);
        _disposeHttpClient = disposeHttpClient;

        Metadata = new ChatClientMetadata(Provider, RequestUri.IsAbsoluteUri ? RequestUri : null, ModelId);
    }

    public ChatClientMetadata Metadata { get; }

    public string Provider { get; }

    public string ModelId { get; }

    public string Protocol { get; }

    public ISet<string> SessionCallIds { get; }

    /// <summary>The URL every request is posted to.</summary>
    public Uri RequestUri { get; }

    /// <summary>
    ///     The origin <c>&lt;provider&gt;|&lt;model&gt;|&lt;protocol&gt;</c> this client stamps on its updates when the
    ///     request names no other model (AD-3).
    /// </summary>
    public string Origin => ProtocolClientSupport.Origin(_originProvider, ModelId, Protocol);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation]
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);

        var effectiveModelId = options?.ModelId ?? ModelId;
        var origin = ProtocolClientSupport.Origin(_originProvider, effectiveModelId, Protocol);
        var body = BuildRequestBody(chatMessages, options, effectiveModelId, origin);

        await using var attempt = await OpenAsync(body, cancellationToken).ConfigureAwait(false);
        var state = new StreamState(attempt.Secret);

        ChatResponseUpdate Update(AIContent? content = null, ChatFinishReason? finishReason = null)
        {
            return new ChatResponseUpdate
            {
                Contents = content is null ? [] : [content],
                Role = ChatRole.Assistant,
                MessageId = attempt.MessageId,
                ModelId = effectiveModelId,
                FinishReason = finishReason,
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    [ProtocolClientSupport.OriginKey] = origin
                }
            };
        }

        var hasEvent = attempt.HasFirstEvent;
        while (hasEvent)
        {
            // Text and thinking go out as they arrive; message_stop yields the finish reason and ends the read.
            var content = state.Handle(attempt.Events.Current);
            if (state.Terminal)
            {
                yield return Update(finishReason: state.FinishReason);

                break;
            }

            if (content != null) yield return Update(content);

            try
            {
                hasEvent = await attempt.Events.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new TurnFailureException("SSE stream interrupted after first event was received.", ex);
            }
        }

        // A clean end without message_stop is a truncated response; never commit it.
        if (!state.Terminal) throw new TurnFailureException("SSE stream ended without a terminal event (message_stop).");

        // The loop keeps one protected string per assistant message, so every thinking block goes in one update.
        if (state.ThinkingBlocks.Count > 0)
            yield return Update(new TextReasoningContent(string.Empty)
            {
                ProtectedData = new JsonArray(state.ThinkingBlocks.Select(b => (JsonNode?)b.ToJson()).ToArray()).ToJsonString()
            });

        // Tool calls only now, as complete FunctionCallContent items with ids unique in the session.
        if (state.Calls.HasCalls)
        {
            var calls = state.Calls.GetFunctionCalls(SessionCallIds);
            if (calls.Count > 0)
            {
                var update = Update();
                update.Contents = calls.Cast<AIContent>().ToList();

                yield return update;
            }
        }

        // Token usage last, as MEAI UsageContent; nothing above this client sees the wire field names.
        if (state.Usage != null) yield return Update(new UsageContent(state.Usage));
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);

        var reasoning = new StringBuilder();
        var text = new StringBuilder();
        var toolCalls = new List<FunctionCallContent>();
        string? protectedReasoning = null;
        string? messageId = null;
        var effectiveModelId = options?.ModelId ?? ModelId;
        var origin = ProtocolClientSupport.Origin(_originProvider, effectiveModelId, Protocol);
        ChatFinishReason? finishReason = null;
        UsageDetails? usage = null;

        await foreach (var update in GetStreamingResponseAsync(chatMessages, options, cancellationToken).ConfigureAwait(false))
        {
            foreach (var content in update.Contents)
                switch (content)
                {
                    case UsageContent uc:
                        // Usage belongs to the response, never to the assistant message (one per stream).
                        usage = uc.Details;

                        break;
                    case TextReasoningContent rc:
                        reasoning.Append(rc.Text);
                        protectedReasoning ??= rc.ProtectedData;

                        break;
                    case TextContent tc:
                        text.Append(tc.Text);

                        break;
                    case FunctionCallContent fcc:
                        toolCalls.Add(fcc);

                        break;
                }

            messageId = update.MessageId ?? messageId;
            finishReason = update.FinishReason ?? finishReason;
        }

        var contents = new List<AIContent>();
        if (reasoning.Length > 0 || protectedReasoning != null) contents.Add(new TextReasoningContent(reasoning.ToString()) { ProtectedData = protectedReasoning });

        if (text.Length > 0) contents.Add(new TextContent(text.ToString()));

        contents.AddRange(toolCalls);

        var assistantMessage = new ChatMessage(ChatRole.Assistant, contents)
        {
            MessageId = messageId,
            AdditionalProperties = new AdditionalPropertiesDictionary { [ProtocolClientSupport.OriginKey] = origin }
        };

        return new ChatResponse(assistantMessage)
        {
            ModelId = effectiveModelId,
            FinishReason = finishReason,
            Usage = usage,
            AdditionalProperties = new AdditionalPropertiesDictionary { [ProtocolClientSupport.OriginKey] = origin }
        };
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceType == typeof(AnthropicMessagesClient) || serviceType == typeof(IChatClient)) return this;

        if (serviceType == typeof(ChatClientMetadata)) return Metadata;

        if (serviceType == typeof(HttpClient)) return _httpClient;

        return null;
    }

    public void Dispose()
    {
        if (_disposeHttpClient) _httpClient.Dispose();
    }

    /// <summary>
    ///     Sends the request until its stream has produced a first SSE event (or ended cleanly). Each attempt gets a fresh
    ///     <c>MessageId</c>. A network error, 429, 500–504 or 529 is retried with backoff up to the retry limit; nothing
    ///     after the first event is.
    /// </summary>
    private async Task<SseAttempt> OpenAsync(string body, CancellationToken cancellationToken)
    {
        var secret = _profile.ApiKey ?? _profile.Provider?.ApiKey;

        for (var attempt = 1;; attempt++)
        {
            var messageId = $"msg_{Guid.NewGuid():N}";

            using var request = CreateHttpRequestMessage(body, secret);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt <= _maxRetries)
            {
                await Task.Delay(ProtocolClientSupport.GetBackoff(_initialBackoff, attempt), cancellationToken).ConfigureAwait(false);

                continue;
            }

            if (IsTransient(response.StatusCode) && attempt <= _maxRetries)
            {
                var retryAfter = response.Headers.RetryAfter;
                response.Dispose();
                await Task.Delay(ProtocolClientSupport.GetBackoff(_initialBackoff, attempt, retryAfter), cancellationToken).ConfigureAwait(false);

                continue;
            }

            // A "prompt is too long" rejection keeps its body, so ContextOverflow recognizes it.
            if (!response.IsSuccessStatusCode) await ProtocolClientSupport.ThrowForStatusAsync(response, cancellationToken, secret).ConfigureAwait(false);

            var opened = new SseAttempt(response, messageId, secret);
            try
            {
                await opened.ReadFirstEventAsync(cancellationToken).ConfigureAwait(false);

                return opened;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException && attempt <= _maxRetries && !cancellationToken.IsCancellationRequested)
            {
                // The connection dropped before any event arrived: nothing was streamed, so the request can be sent again.
                await opened.DisposeAsync().ConfigureAwait(false);
                await Task.Delay(ProtocolClientSupport.GetBackoff(_initialBackoff, attempt), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await opened.DisposeAsync().ConfigureAwait(false);

                throw;
            }
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode)
    {
        return ProtocolClientSupport.IsTransientStatusCode(statusCode) || (int)statusCode == OverloadedStatusCode;
    }

    private HttpRequestMessage CreateHttpRequestMessage(string body, string? secret)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, RequestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (!string.IsNullOrWhiteSpace(secret)) request.Headers.TryAddWithoutValidation(ApiKeyHeader, secret);

        request.Headers.TryAddWithoutValidation(VersionHeader, ApiVersion);

        // Header extras last, so a profile can replace any of the headers above.
        ProtocolClientSupport.ApplyHeaderExtras(request, _profile, true);

        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        return request;
    }

    private string BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin)
    {
        var (system, messages) = BuildMessages(chatMessages, origin);
        var body = new JsonObject
        {
            ["model"] = effectiveModelId,
            ["max_tokens"] = options?.MaxOutputTokens ?? DefaultMaxTokens,
            ["stream"] = true,

            // Automatic prompt caching: the provider places the breakpoint at the end of the cacheable prefix.
            ["cache_control"] = new JsonObject { ["type"] = "ephemeral" }
        };

        if (system.Length > 0) body["system"] = system;

        body["messages"] = messages;

        var tools = BuildTools(options);
        if (tools.Count > 0)
        {
            body["tools"] = tools;
            if (BuildToolChoice(options) is { } toolChoice) body["tool_choice"] = toolChoice;
        }

        // Summarized thinking, so the reasoning stays visible; the models default to omitting it.
        body["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };

        if (!string.IsNullOrWhiteSpace(_profile.ReasoningEffort)) body["output_config"] = new JsonObject { ["effort"] = _profile.ReasoningEffort };

        var temperature = options?.Temperature ?? _profile.Sampling?.Temperature;
        if (temperature.HasValue) body["temperature"] = temperature.Value;

        var topP = options?.TopP ?? _profile.Sampling?.TopP;
        if (topP.HasValue) body["top_p"] = topP.Value;

        var topK = options?.TopK ?? _profile.Sampling?.TopK;
        if (topK.HasValue) body["top_k"] = topK.Value;

        // Body extras last: one with the name of a field above replaces it (extras.max_tokens, extras.thinking, …).
        // Header extras and client flags stay out.
        if (_profile.Extras != null)
            foreach (var (key, value) in _profile.Extras)
            {
                if (value == null || ProtocolClientSupport.IsHeaderExtra(key) || ProtocolClientSupport.IsClientFlagExtra(key)) continue;

                if (ProtocolClientSupport.IsSupportedJsonType(value)) body[key] = JsonSerializer.SerializeToNode(value);
            }

        return body.ToJsonString();
    }

    /// <summary>
    ///     The system messages before the first other message become <c>system</c>; everything after becomes
    ///     <c>messages</c> in transcript order, with consecutive messages of one role merged (tool results first) and
    ///     empty text blocks, and messages left without blocks, dropped.
    /// </summary>
    private static (string System, JsonArray Messages) BuildMessages(IEnumerable<ChatMessage> chatMessages, string origin)
    {
        var transcript = chatMessages as IReadOnlyList<ChatMessage> ?? chatMessages.ToList();
        var system = new List<string>();
        var turns = new List<(string Role, List<JsonObject> Blocks)>();
        var leadingSystem = true;

        // Thinking goes back for the current turn only: the assistant messages after the last user message.
        var lastUser = -1;
        for (var i = 0; i < transcript.Count; i++)
            if (transcript[i].Role == ChatRole.User)
                lastUser = i;

        for (var i = 0; i < transcript.Count; i++)
        {
            var msg = transcript[i];
            if (msg.Role == ChatRole.System)
            {
                var text = ProtocolClientSupport.ExtractText(msg);
                if (leadingSystem)
                    system.Add(text);
                else

                    // A system message later in the transcript cannot change the system prompt; it is user text.
                    turns.Add(("user", [TextBlock(text)]));

                continue;
            }

            leadingSystem = false;

            if (msg.Role == ChatRole.Assistant)
            {
                var blocks = new List<JsonObject>();

                // The raw thinking blocks first, exactly as received, and only back to the origin that produced them
                // (AD-3). Readable reasoning text is never sent on its own.
                if (i > lastUser && ProtocolClientSupport.HasOrigin(msg, origin))
                    foreach (var reasoning in msg.Contents.OfType<TextReasoningContent>())
                        AddThinkingBlocks(blocks, reasoning.ProtectedData);

                blocks.Add(TextBlock(ProtocolClientSupport.ExtractText(msg)));

                foreach (var call in msg.Contents.OfType<FunctionCallContent>())
                    blocks.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = WireId(call.CallId),
                        ["name"] = call.Name,
                        ["input"] = InputObject(call)
                    });

                turns.Add(("assistant", blocks));
            }
            else if (msg.Role == ChatRole.Tool)
            {
                var blocks = msg.Contents.OfType<FunctionResultContent>()
                    .Select(result => new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = WireId(result.CallId),
                        ["content"] = ProtocolClientSupport.ToolResultText(result)
                    })
                    .ToList();

                // A tool message without results has no call to answer; its text still reaches the model.
                if (blocks.Count == 0) blocks.Add(TextBlock(ProtocolClientSupport.ExtractText(msg)));

                turns.Add(("user", blocks));
            }
            else
            {
                turns.Add(("user", [TextBlock(ProtocolClientSupport.ExtractText(msg))]));
            }
        }

        var messages = new JsonArray();
        string? role = null;
        var merged = new List<JsonObject>();

        void Flush()
        {
            if (role == null || merged.Count == 0) return;

            // Tool results lead their user message, as the API requires.
            var content = new JsonArray();
            foreach (var block in merged.Where(IsToolResult).Concat(merged.Where(b => !IsToolResult(b)))) content.Add(block);

            messages.Add(new JsonObject { ["role"] = role, ["content"] = content });
            merged = [];
        }

        foreach (var (turnRole, blocks) in turns)
        {
            var kept = blocks.Where(b => !IsEmptyText(b)).ToList();
            if (kept.Count == 0) continue;

            if (turnRole != role)
            {
                Flush();
                role = turnRole;
            }

            merged.AddRange(kept);
        }

        Flush();

        return (string.Join("\n\n", system.Where(t => t.Length > 0)), messages);
    }

    /// <summary>
    ///     A call id as the API accepts it (<c>^[a-zA-Z0-9_-]+$</c>): unchanged when it already matches, else each other
    ///     character replaced by <c>_</c> plus a short hash of the original, so ids from another provider (Kimi's
    ///     <c>functions.Read:0</c>) stay distinct and map the same way on every request, for the call and its result alike.
    /// </summary>
    private static string WireId(string callId)
    {
        if (ValidId.IsMatch(callId)) return callId;

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(callId)))[..8];

        return InvalidIdChar.Replace(callId, "_") + "_" + hash;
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
            if (JsonNode.Parse(ProtocolClientSupport.ArgumentsJson(call)) is JsonObject input) return input;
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
        if (string.IsNullOrWhiteSpace(protectedData)) return;

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(protectedData);
        }
        catch (JsonException)
        {
            return;
        }

        if (parsed is not JsonArray items) return;

        foreach (var item in items)
            if (item is JsonObject block && block["type"] is JsonValue type && type.TryGetValue<string>(out var name) &&
                name is "thinking" or "redacted_thinking")
                blocks.Add((JsonObject)block.DeepClone());
    }

    private static JsonArray BuildTools(ChatOptions? options)
    {
        var tools = new JsonArray();

        if (options?.Tools == null) return tools;

        foreach (var tool in options.Tools)
            if (tool is AIFunction function)
                tools.Add(new JsonObject
                {
                    ["name"] = function.Name,
                    ["description"] = function.Description,
                    ["input_schema"] = InputSchema(function.JsonSchema)
                });

        return tools;
    }

    /// <summary>
    ///     A function's JSON schema without the top-level <c>oneOf</c>, <c>allOf</c> and <c>anyOf</c> the API rejects there
    ///     (for example <c>Symbols</c>' "exactly one of"). The tool still validates its arguments against the whole
    ///     schema at the choke point (AD-6), and the same schema always gives the same bytes (AD-5).
    /// </summary>
    private static JsonNode? InputSchema(JsonElement schema)
    {
        var node = JsonSerializer.SerializeToNode(schema);
        if (node is JsonObject root)
            foreach (var combinator in TopLevelCombinators)
                root.Remove(combinator);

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

        return trimmed.EndsWith(MessagesPath, StringComparison.OrdinalIgnoreCase)
            ? new Uri(trimmed, UriKind.RelativeOrAbsolute)
            : new Uri(trimmed + MessagesPath, UriKind.RelativeOrAbsolute);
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
            if (streamed.Length == 0) return;

            var initial = block[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;
            block[name] = initial + streamed;
        }
    }

    /// <summary>What one stream has produced so far. <see cref="Handle" /> turns each SSE event into at most one content.</summary>
    private sealed class StreamState(string? secret)
    {
        private readonly Dictionary<int, CapturedBlock> _thinkingByIndex = new();
        private readonly Dictionary<int, string> _toolInputAtStart = new();
        private readonly HashSet<int> _toolInputStreamed = [];
        private long? _cacheCreationTokens;
        private long? _cacheReadTokens;
        private long? _inputTokens;
        private long? _outputTokens;
        private bool _sawUsage;
        private string? _stopReason;
        private long? _thinkingTokens;

        /// <summary>Every <c>thinking</c> and <c>redacted_thinking</c> block, in the order they started.</summary>
        public List<CapturedBlock> ThinkingBlocks { get; } = [];

        public ToolCallAccumulator Calls { get; } = new();

        /// <summary>Whether <c>message_stop</c> arrived.</summary>
        public bool Terminal { get; private set; }

        public ChatFinishReason? FinishReason { get; private set; }

        /// <summary>
        ///     The usage the stream reported: input counts the uncached, cache-write and cache-read tokens, cached is the
        ///     cache reads, and total is input plus output.
        /// </summary>
        public UsageDetails? Usage
        {
            get
            {
                if (!_sawUsage) return null;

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

        /// <exception cref="TurnFailureException">The event is an error, ends the message for an unknown reason, or is not JSON.</exception>
        public AIContent? Handle(SseItem<string> item)
        {
            var data = item.Data;

            if (string.IsNullOrWhiteSpace(data)) return null;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(data);
            }
            catch (JsonException ex)
            {
                throw new TurnFailureException($"SSE stream carried a malformed JSON chunk: {ex.Message}", ex);
            }

            using (doc)
            {
                var root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object) return null;

                switch (Text(root, "type") ?? item.EventType)
                {
                    case "message_start":
                        if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object) ReadUsage(message);

                        return null;

                    case "content_block_start":
                        return StartBlock(root);

                    case "content_block_delta":
                        return Delta(root);

                    case "content_block_stop":
                        StopBlock(root);

                        return null;

                    case "message_delta":
                        if (root.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object &&
                            Text(delta, "stop_reason") is { } stopReason)
                            _stopReason = stopReason;

                        ReadUsage(root);

                        return null;

                    case "message_stop":
                        FinishReason = _stopReason switch
                        {
                            "tool_use" => ChatFinishReason.ToolCalls,
                            "end_turn" or "stop_sequence" => Calls.HasCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop,
                            "max_tokens" or "model_context_window_exceeded" => ChatFinishReason.Length,
                            "refusal" => ChatFinishReason.ContentFilter,
                            _ => throw new TurnFailureException($"Anthropic stream ended with stop reason {Clean(_stopReason) ?? "none"}.")
                        };

                        Terminal = true;

                        return null;

                    case "error":
                        // The error fields are under "error", or on the event itself.
                        var error = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;

                        throw new TurnFailureException($"Anthropic stream error: {DescribeError(error)}");

                    default:
                        // ping, and events a later API version adds.
                        return null;
                }
            }
        }

        private AIContent? StartBlock(JsonElement root)
        {
            var index = Index(root);
            if (!root.TryGetProperty("content_block", out var block) || block.ValueKind != JsonValueKind.Object) return null;

            switch (Text(block, "type"))
            {
                case "text":
                    return Text(block, "text") is { Length: > 0 } text ? new TextContent(text) : null;

                case "thinking":
                    var thinking = new CapturedBlock((JsonObject)JsonNode.Parse(block.GetRawText())!);
                    ThinkingBlocks.Add(thinking);
                    _thinkingByIndex[index] = thinking;

                    // An empty reasoning update starts the loop's thinking timer before any text arrives.
                    return new TextReasoningContent(string.Empty);

                case "redacted_thinking":
                    // Kept as raw JSON, so the block goes back to the provider with every value unchanged.
                    ThinkingBlocks.Add(new CapturedBlock((JsonObject)JsonNode.Parse(block.GetRawText())!));

                    return null;

                case "tool_use":
                    Calls.AddDelta(index, Text(block, "id"), Text(block, "name"), null);

                    // The input normally streams as input_json_delta; a start that already holds it is the fallback.
                    if (block.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object && input.EnumerateObject().Any())
                        _toolInputAtStart[index] = input.GetRawText();

                    return null;

                default:
                    return null;
            }
        }

        private AIContent? Delta(JsonElement root)
        {
            var index = Index(root);
            if (!root.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object) return null;

            switch (Text(delta, "type"))
            {
                case "text_delta":
                    return Text(delta, "text") is { Length: > 0 } text ? new TextContent(text) : null;

                case "thinking_delta":
                    var thinking = Text(delta, "thinking");
                    if (_thinkingByIndex.TryGetValue(index, out var block)) block.Thinking.Append(thinking);

                    return string.IsNullOrEmpty(thinking) ? null : new TextReasoningContent(thinking);

                case "signature_delta":
                    if (_thinkingByIndex.TryGetValue(index, out block)) block.Signature.Append(Text(delta, "signature"));

                    return null;

                case "input_json_delta":
                    var fragment = Text(delta, "partial_json");
                    if (!string.IsNullOrEmpty(fragment)) _toolInputStreamed.Add(index);

                    Calls.AddDelta(index, null, null, fragment);

                    return null;

                default:
                    return null;
            }
        }

        private void StopBlock(JsonElement root)
        {
            var index = Index(root);
            if (_toolInputAtStart.TryGetValue(index, out var input) && !_toolInputStreamed.Contains(index)) Calls.AddDelta(index, null, null, input);
        }

        /// <summary>Reads the <c>usage</c> of <paramref name="parent" />; each count it has replaces the one read before.</summary>
        private void ReadUsage(JsonElement parent)
        {
            if (!parent.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return;

            _sawUsage = true;
            _inputTokens = Number(usage, "input_tokens") ?? _inputTokens;
            _cacheCreationTokens = Number(usage, "cache_creation_input_tokens") ?? _cacheCreationTokens;
            _cacheReadTokens = Number(usage, "cache_read_input_tokens") ?? _cacheReadTokens;
            _outputTokens = Number(usage, "output_tokens") ?? _outputTokens;
            if (usage.TryGetProperty("output_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
                _thinkingTokens = Number(details, "thinking_tokens") ?? _thinkingTokens;
        }

        /// <summary><c>&lt;type&gt;: &lt;message&gt;</c>, with whichever of the two the error names.</summary>
        private string DescribeError(JsonElement error)
        {
            // The error event's own type is not a kind of error.
            var type = Text(error, "type") is { } t && t != "error" ? Clean(t) : null;
            var message = Clean(Text(error, "message"));

            return (type, message) switch
            {
                (not null, not null) => $"{type}: {message}",
                (not null, null) => type,
                (null, not null) => message,
                _ => "no error details"
            };
        }

        /// <summary>Server-provided text for an exception message: no credential, and at most 1000 characters.</summary>
        private string? Clean(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            text = ProtocolClientSupport.Redact(text.Trim(), secret);

            return text.Length > ProtocolClientSupport.MaxErrorBodyChars ? text[..ProtocolClientSupport.MaxErrorBodyChars] : text;
        }

        private static int Index(JsonElement root)
        {
            return Number(root, "index") is long index and >= 0 and <= int.MaxValue ? (int)index : 0;
        }

        private static string? Text(JsonElement parent, string name)
        {
            return parent.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
        }

        private static long? Number(JsonElement parent, string name)
        {
            return parent.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value)
                ? value
                : null;
        }
    }
}
