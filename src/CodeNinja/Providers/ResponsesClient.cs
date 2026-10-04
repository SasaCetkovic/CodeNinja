using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
/// Custom <see cref="IChatClient"/> for the Responses protocol in the Codex request format (FR32, NFR24), selected by
/// the profile value <c>protocol: "responses"</c>. It is the single owner of that wire format, verified against the
/// openai/codex <c>main</c> source on 2026-10-04 (commit <c>afb436df8b70</c>) and not yet against the live service.
/// With <c>provider.auth: "chatgpt"</c> every attempt is signed with the ChatGPT sign-in; otherwise with the profile's
/// API key. It keeps the protocol-client contract (AD-4): text and reasoning stream as updates, tool calls are emitted
/// complete at the end of the stream, each attempt has a fresh <c>MessageId</c>, call ids are unique in the session,
/// and a request is retried only before its first SSE event. Encrypted reasoning items travel as one opaque JSON array
/// in <see cref="TextReasoningContent.ProtectedData"/> and are sent back unchanged to the same origin only (AD-3);
/// readable reasoning text is never sent.
/// </summary>
public sealed class ResponsesClient : IChatClient
{
    /// <summary>The endpoint of a profile with the ChatGPT sign-in and no <c>provider.endpoint</c>.</summary>
    public const string DefaultChatGptEndpoint = "https://chatgpt.com/backend-api/codex";

    /// <summary>The endpoint of an API-key profile with no <c>provider.endpoint</c>.</summary>
    public const string DefaultApiEndpoint = "https://api.openai.com/v1";

    /// <summary>The header that names the ChatGPT account (workspace) a request is billed to.</summary>
    public const string AccountIdHeader = "ChatGPT-Account-ID";

    public const string OriginatorHeader = "originator";

    /// <summary>The header that carries <see cref="SessionId"/>.</summary>
    public const string SessionIdHeader = "session-id";

    private const string ParallelToolCallsExtra = "parallel_tool_calls";

    private static readonly string UserAgent = "codeninja/" + ProductVersion();

    private readonly HttpClient _httpClient;
    private readonly Profile _profile;
    private readonly Func<CancellationToken, Task<ChatGptAccess>>? _access;
    private readonly bool _chatGptAuth;
    private readonly string _provider;
    private readonly string _originProvider;
    private readonly string _modelId;
    private readonly string _protocol;
    private readonly Uri _requestUri;
    private readonly int _maxRetries;
    private readonly TimeSpan _initialBackoff;
    private readonly ISet<string> _sessionCallIds;
    private readonly bool _disposeHttpClient;

    public ChatClientMetadata Metadata { get; }
    public string Provider => _provider;
    public string ModelId => _modelId;
    public string Protocol => _protocol;
    public ISet<string> SessionCallIds => _sessionCallIds;

    /// <summary>The URL every request is posted to.</summary>
    public Uri RequestUri => _requestUri;

    /// <summary>
    /// One GUID per client instance, sent as the <c>session-id</c> header and as <c>prompt_cache_key</c>, so the
    /// requests of one client share a prompt cache.
    /// </summary>
    public string SessionId { get; } = Guid.NewGuid().ToString();

    /// <summary>
    /// The origin <c>&lt;provider&gt;|&lt;model&gt;|&lt;protocol&gt;</c> this client stamps on its updates when the
    /// request names no other model (AD-3).
    /// </summary>
    public string Origin => ProtocolClientSupport.Origin(_originProvider, _modelId, _protocol);

    /// <param name="httpClient">The transport; disposed with the client when <paramref name="disposeHttpClient"/> is set.</param>
    /// <param name="profile">The profile; its <c>provider.auth</c> decides how requests are signed.</param>
    /// <param name="access">The ChatGPT sign-in (<see cref="ChatGptSignIn.GetAccessAsync"/>), asked before every
    /// attempt. Required for a profile with <c>provider.auth: "chatgpt"</c> and ignored for any other.</param>
    /// <param name="maxRetries">Retries of a network error, 429 or 500–504 before the first SSE event.</param>
    /// <param name="initialBackoff">The first retry's wait, doubled for each further one; 50 ms by default.</param>
    /// <param name="sessionCallIds">The session's tool-call ids, so a reused id is replaced by a new one.</param>
    public ResponsesClient(
        HttpClient httpClient,
        Profile profile,
        Func<CancellationToken, Task<ChatGptAccess>>? access = null,
        int maxRetries = 3,
        TimeSpan? initialBackoff = null,
        ISet<string>? sessionCallIds = null,
        bool disposeHttpClient = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _chatGptAuth = ProtocolClientSupport.UsesChatGptSignIn(profile);
        if (_chatGptAuth && access == null)
        {
            throw new ArgumentException(
                $"A profile with provider.auth '{ProviderSettings.ChatGptAuth}' needs the ChatGPT sign-in.", nameof(access));
        }

        _access = _chatGptAuth ? access : null;
        _provider = ProtocolClientSupport.ResolveProvider(profile, null);
        _originProvider = ProtocolClientSupport.ResolveOriginProvider(profile, _provider);
        _modelId = profile.ModelId ?? "default";
        _protocol = ProtocolClientSupport.ProtocolOf(profile);
        _requestUri = ResolveRequestUri(profile, _chatGptAuth);
        _maxRetries = maxRetries >= 0 ? maxRetries : 3;
        _initialBackoff = initialBackoff ?? TimeSpan.FromMilliseconds(50);
        _sessionCallIds = sessionCallIds ?? new HashSet<string>(StringComparer.Ordinal);
        _disposeHttpClient = disposeHttpClient;

        Metadata = new ChatClientMetadata(_provider, _requestUri.IsAbsoluteUri ? _requestUri : null, _modelId);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);

        string effectiveModelId = options?.ModelId ?? _modelId;
        string origin = ProtocolClientSupport.Origin(_originProvider, effectiveModelId, _protocol);
        string body = BuildRequestBody(chatMessages, options, effectiveModelId, origin);

        await using var attempt = await OpenAsync(body, cancellationToken).ConfigureAwait(false);
        var state = new StreamState(attempt.Secret);

        ChatResponseUpdate Update(AIContent? content = null, ChatFinishReason? finishReason = null) => new()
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

        bool hasEvent = attempt.HasFirstEvent;
        while (hasEvent)
        {
            // Text and reasoning go out as they arrive; a terminal event yields the finish reason and ends the read.
            var content = state.Handle(attempt.Events.Current);
            if (state.Terminal)
            {
                yield return Update(finishReason: state.FinishReason);
                break;
            }

            if (content != null)
            {
                yield return Update(content);
            }

            try
            {
                hasEvent = await attempt.Events.MoveNextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new TurnFailureException("SSE stream interrupted after first event was received.", ex);
            }
        }

        // A clean end without response.completed or response.incomplete is a truncated response; never commit it.
        if (!state.Terminal)
        {
            throw new TurnFailureException(
                "SSE stream ended without a terminal event (response.completed or response.incomplete).");
        }

        // The loop keeps one protected string per assistant message, so every reasoning item goes in one update.
        if (state.ReasoningItems.Count > 0)
        {
            yield return Update(new TextReasoningContent(string.Empty)
            {
                ProtectedData = "[" + string.Join(",", state.ReasoningItems) + "]"
            });
        }

        // Tool calls only now, as complete FunctionCallContent items with ids unique in the session.
        if (state.Calls.HasCalls)
        {
            var calls = state.Calls.GetFunctionCalls(_sessionCallIds);
            if (calls.Count > 0)
            {
                var update = Update();
                update.Contents = calls.Cast<AIContent>().ToList();
                yield return update;
            }
        }

        // Token usage last, as MEAI UsageContent; nothing above this client sees the wire field names.
        if (state.Usage != null)
        {
            yield return Update(new UsageContent(state.Usage));
        }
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
        string effectiveModelId = options?.ModelId ?? _modelId;
        string origin = ProtocolClientSupport.Origin(_originProvider, effectiveModelId, _protocol);
        ChatFinishReason? finishReason = null;
        UsageDetails? usage = null;

        await foreach (var update in GetStreamingResponseAsync(chatMessages, options, cancellationToken).ConfigureAwait(false))
        {
            foreach (var content in update.Contents)
            {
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
            }

            messageId = update.MessageId ?? messageId;
            finishReason = update.FinishReason ?? finishReason;
        }

        var contents = new List<AIContent>();
        if (reasoning.Length > 0 || protectedReasoning != null)
        {
            contents.Add(new TextReasoningContent(reasoning.ToString()) { ProtectedData = protectedReasoning });
        }

        if (text.Length > 0)
        {
            contents.Add(new TextContent(text.ToString()));
        }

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
        if (serviceType == typeof(ResponsesClient) || serviceType == typeof(IChatClient))
        {
            return this;
        }

        if (serviceType == typeof(ChatClientMetadata))
        {
            return Metadata;
        }

        if (serviceType == typeof(HttpClient))
        {
            return _httpClient;
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposeHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    /// <summary>
    /// Sends the request until its stream has produced a first SSE event (or ended cleanly). Each attempt asks the
    /// sign-in again and gets a fresh <c>MessageId</c>. A network error, 429 or 500–504 is retried with backoff up to
    /// the retry limit; nothing after the first event is.
    /// </summary>
    private async Task<Attempt> OpenAsync(string body, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            string messageId = $"msg_{Guid.NewGuid():N}";

            // A ChatGptSignInException fails the turn with its own message; signing in is not something a retry fixes.
            ChatGptAccess? access = _access is null ? null : await _access(cancellationToken).ConfigureAwait(false);
            string? secret = access is not null ? access.AccessToken : _profile.ApiKey ?? _profile.Provider?.ApiKey;

            using var request = CreateHttpRequestMessage(body, access, secret);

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

            if (ProtocolClientSupport.IsTransientStatusCode(response.StatusCode) && attempt <= _maxRetries)
            {
                var retryAfter = response.Headers.RetryAfter;
                response.Dispose();
                await Task.Delay(ProtocolClientSupport.GetBackoff(_initialBackoff, attempt, retryAfter), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                string? hint = _chatGptAuth && response.StatusCode == HttpStatusCode.Unauthorized ? ChatGptSignIn.LoginHint : null;
                await ProtocolClientSupport.ThrowForStatusAsync(response, cancellationToken, secret, hint).ConfigureAwait(false);
            }

            var opened = new Attempt(response, messageId, secret);
            try
            {
                await opened.ReadFirstEventAsync(cancellationToken).ConfigureAwait(false);
                return opened;
            }
            catch (Exception ex) when ((ex is HttpRequestException or IOException) && attempt <= _maxRetries && !cancellationToken.IsCancellationRequested)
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

    private HttpRequestMessage CreateHttpRequestMessage(string body, ChatGptAccess? access, string? secret)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _requestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (!string.IsNullOrWhiteSpace(secret))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }

        if (!string.IsNullOrWhiteSpace(access?.AccountId))
        {
            request.Headers.TryAddWithoutValidation(AccountIdHeader, access.AccountId);
        }

        request.Headers.TryAddWithoutValidation(OriginatorHeader, ChatGptOAuth.Originator);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation(SessionIdHeader, SessionId);

        // Header extras last, so a profile can replace any of the headers above.
        ProtocolClientSupport.ApplyHeaderExtras(request, _profile, replace: true);

        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private string BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin)
    {
        var (instructions, input) = BuildInput(chatMessages, origin);
        var body = new JsonObject
        {
            ["model"] = effectiveModelId,
            ["stream"] = true,
            ["instructions"] = instructions,
            ["input"] = input
        };

        var tools = BuildTools(options);
        if (tools.Count > 0)
        {
            body["tools"] = tools;
        }

        body["tool_choice"] = BuildToolChoice(options);
        body[ParallelToolCallsExtra] = true;

        var reasoning = new JsonObject();
        if (!string.IsNullOrWhiteSpace(_profile.ReasoningEffort))
        {
            reasoning["effort"] = _profile.ReasoningEffort;
        }

        reasoning["summary"] = "auto";
        body["reasoning"] = reasoning;
        body["store"] = false;
        body["include"] = new JsonArray("reasoning.encrypted_content");
        body["prompt_cache_key"] = SessionId;

        double? temperature = options?.Temperature ?? _profile.Sampling?.Temperature;
        if (temperature.HasValue)
        {
            body["temperature"] = temperature.Value;
        }

        double? topP = options?.TopP ?? _profile.Sampling?.TopP;
        if (topP.HasValue)
        {
            body["top_p"] = topP.Value;
        }

        if (options?.MaxOutputTokens is int maxOutputTokens)
        {
            body["max_output_tokens"] = maxOutputTokens;
        }

        // Body extras last: one with the name of a field above replaces it. Header extras and client flags stay out.
        if (_profile.Extras != null)
        {
            foreach (var (key, value) in _profile.Extras)
            {
                if (value == null || ProtocolClientSupport.IsHeaderExtra(key) || ProtocolClientSupport.IsClientFlagExtra(key))
                {
                    continue;
                }

                if (string.Equals(key, ParallelToolCallsExtra, StringComparison.OrdinalIgnoreCase))
                {
                    if (ProtocolClientSupport.TryConvertBool(value, out bool parallel))
                    {
                        body[ParallelToolCallsExtra] = parallel;
                    }
                }
                else if (ProtocolClientSupport.IsSupportedJsonType(value))
                {
                    body[key] = JsonSerializer.SerializeToNode(value);
                }
            }
        }

        return body.ToJsonString();
    }

    /// <summary>
    /// The system messages before the first other message become <c>instructions</c>; everything after becomes
    /// <c>input</c> items in transcript order.
    /// </summary>
    private static (string Instructions, JsonArray Input) BuildInput(IEnumerable<ChatMessage> chatMessages, string origin)
    {
        var instructions = new List<string>();
        var input = new JsonArray();
        bool leadingSystem = true;

        foreach (var msg in chatMessages)
        {
            if (msg.Role == ChatRole.System)
            {
                string text = ProtocolClientSupport.ExtractText(msg);
                if (leadingSystem)
                {
                    instructions.Add(text);
                }
                else
                {
                    // A system message later in the transcript cannot change the instructions; it is a developer message.
                    input.Add(MessageItem("developer", "input_text", text));
                }

                continue;
            }

            leadingSystem = false;

            if (msg.Role == ChatRole.User)
            {
                input.Add(MessageItem("user", "input_text", ProtocolClientSupport.ExtractText(msg)));
            }
            else if (msg.Role == ChatRole.Assistant)
            {
                // Encrypted reasoning first, and only back to the origin that produced it (AD-3). Readable reasoning
                // text is never sent on this protocol.
                if (HasOrigin(msg, origin))
                {
                    foreach (var reasoning in msg.Contents.OfType<TextReasoningContent>())
                    {
                        AddReasoningItems(input, reasoning.ProtectedData);
                    }
                }

                string text = ProtocolClientSupport.ExtractText(msg);
                if (!string.IsNullOrEmpty(text))
                {
                    input.Add(MessageItem("assistant", "output_text", text));
                }

                foreach (var call in msg.Contents.OfType<FunctionCallContent>())
                {
                    input.Add(new JsonObject
                    {
                        ["type"] = "function_call",
                        ["call_id"] = call.CallId,
                        ["name"] = call.Name,
                        ["arguments"] = ProtocolClientSupport.ArgumentsJson(call)
                    });
                }
            }
            else if (msg.Role == ChatRole.Tool)
            {
                var results = msg.Contents.OfType<FunctionResultContent>().ToList();
                foreach (var result in results)
                {
                    input.Add(new JsonObject
                    {
                        ["type"] = "function_call_output",
                        ["call_id"] = result.CallId,
                        ["output"] = ProtocolClientSupport.ToolResultText(result)
                    });
                }

                // A tool message without results has no call to answer; its text still reaches the model.
                if (results.Count == 0 && ProtocolClientSupport.ExtractText(msg) is { Length: > 0 } toolText)
                {
                    input.Add(MessageItem("user", "input_text", toolText));
                }
            }
            else
            {
                input.Add(MessageItem(msg.Role.Value, "input_text", ProtocolClientSupport.ExtractText(msg)));
            }
        }

        return (string.Join("\n\n", instructions.Where(t => t.Length > 0)), input);
    }

    private static JsonObject MessageItem(string role, string contentType, string text) => new()
    {
        ["type"] = "message",
        ["role"] = role,
        ["content"] = new JsonArray(new JsonObject { ["type"] = contentType, ["text"] = text })
    };

    /// <summary>Whether <paramref name="msg"/> is stamped with <paramref name="origin"/> (provider, model and protocol, ignoring case).</summary>
    private static bool HasOrigin(ChatMessage msg, string origin)
    {
        if (msg.AdditionalProperties == null || !msg.AdditionalProperties.TryGetValue(ProtocolClientSupport.OriginKey, out var value))
        {
            return false;
        }

        // An origin restored from a session file comes back as a JsonElement string.
        string? stamped = value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
            _ => null
        };
        return string.Equals(stamped, origin, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Puts each reasoning item of <paramref name="protectedData"/> (the JSON array this client emitted) into
    /// <paramref name="input"/> with its value unchanged. Data that is not such an array is left out.
    /// </summary>
    private static void AddReasoningItems(JsonArray input, string? protectedData)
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
            if (item is JsonObject)
            {
                input.Add(item.DeepClone());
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
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = function.Name,
                    ["description"] = function.Description,
                    ["strict"] = false,
                    ["parameters"] = JsonSerializer.SerializeToNode(function.JsonSchema)
                });
            }
        }

        return tools;
    }

    private static JsonNode? BuildToolChoice(ChatOptions? options) => options?.ToolMode switch
    {
        NoneChatToolMode => "none",
        RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } =>
            new JsonObject { ["type"] = "function", ["name"] = name },
        RequiredChatToolMode => "required",
        _ => "auto"
    };

    private static Uri ResolveRequestUri(Profile profile, bool chatGptAuth)
    {
        string? endpoint = profile.Provider?.Endpoint;
        string trimmed = string.IsNullOrWhiteSpace(endpoint)
            ? (chatGptAuth ? DefaultChatGptEndpoint : DefaultApiEndpoint)
            : endpoint.Trim().TrimEnd('/');
        return trimmed.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? new Uri(trimmed, UriKind.RelativeOrAbsolute)
            : new Uri(trimmed + "/responses", UriKind.RelativeOrAbsolute);
    }

    private static string ProductVersion()
    {
        var assembly = typeof(ResponsesClient).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            // The build appends "+<commit>"; the release version is the part before it.
            int plus = informational.IndexOf('+');
            return plus < 0 ? informational : informational[..plus];
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    /// <summary>One sent request whose response headers arrived: the response, its SSE events and the attempt's id.</summary>
    private sealed class Attempt(HttpResponseMessage response, string messageId, string? secret) : IAsyncDisposable
    {
        private Stream? _stream;
        private IAsyncEnumerator<SseItem<string>>? _events;

        public string MessageId { get; } = messageId;

        /// <summary>The credential the request was signed with; it is cut out of every server-provided error text.</summary>
        public string? Secret { get; } = secret;

        public bool HasFirstEvent { get; private set; }

        public IAsyncEnumerator<SseItem<string>> Events =>
            _events ?? throw new InvalidOperationException("The stream has not been opened.");

        public async Task ReadFirstEventAsync(CancellationToken cancellationToken)
        {
            _stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            _events = SseParser.Create(_stream).EnumerateAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            HasFirstEvent = await _events.MoveNextAsync().ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_events != null) await _events.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (_stream != null) await _stream.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    response.Dispose();
                }
            }
        }
    }

    /// <summary>What one stream has produced so far. <see cref="Handle"/> turns each SSE event into at most one content.</summary>
    private sealed class StreamState(string? secret)
    {
        private readonly HashSet<string> _textItemIds = new(StringComparer.Ordinal);
        private readonly HashSet<int> _textOutputIndexes = [];
        private bool _untrackedTextDelta;
        private int _callIndex;

        /// <summary>The raw JSON of each <c>reasoning</c> output item, in stream order.</summary>
        public List<string> ReasoningItems { get; } = [];

        public ToolCallAccumulator Calls { get; } = new();

        public UsageDetails? Usage { get; private set; }

        /// <summary>Whether <c>response.completed</c> or an acceptable <c>response.incomplete</c> arrived.</summary>
        public bool Terminal { get; private set; }

        public ChatFinishReason? FinishReason { get; private set; }

        /// <exception cref="TurnFailureException">The event is a failure, or its data is not JSON.</exception>
        public AIContent? Handle(SseItem<string> item)
        {
            string data = item.Data;
            if (string.IsNullOrWhiteSpace(data) || string.Equals(data.Trim(), "[DONE]", StringComparison.Ordinal))
            {
                return null;
            }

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
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                switch (Text(root, "type") ?? item.EventType)
                {
                    case "response.output_text.delta":
                        MarkTextDelta(root);
                        return Text(root, "delta") is { Length: > 0 } text ? new TextContent(text) : null;

                    case "response.reasoning_summary_text.delta":
                    case "response.reasoning_text.delta":
                        return Text(root, "delta") is { Length: > 0 } reasoning ? new TextReasoningContent(reasoning) : null;

                    case "response.reasoning_summary_part.added":
                        // A blank line between the parts of a reasoning summary.
                        return Number(root, "summary_index") > 0 ? new TextReasoningContent("\n\n") : null;

                    case "response.output_item.added":
                        // An empty reasoning update starts the loop's thinking timer before any summary text arrives.
                        return IsItem(root, "reasoning", out _) ? new TextReasoningContent(string.Empty) : null;

                    case "response.output_item.done":
                        return HandleItemDone(root);

                    case "response.completed":
                        ReadUsage(root);
                        Terminal = true;
                        FinishReason = Calls.HasCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop;
                        return null;

                    case "response.incomplete":
                        ReadUsage(root);
                        string? reason = root.TryGetProperty("response", out var incomplete) && incomplete.ValueKind == JsonValueKind.Object &&
                                         incomplete.TryGetProperty("incomplete_details", out var details) && details.ValueKind == JsonValueKind.Object
                            ? Text(details, "reason")
                            : null;
                        FinishReason = reason switch
                        {
                            "max_output_tokens" => ChatFinishReason.Length,
                            "content_filter" => ChatFinishReason.ContentFilter,
                            _ => throw new TurnFailureException($"Responses stream ended incomplete: {Clean(reason) ?? "no reason given"}")
                        };
                        Terminal = true;
                        return null;

                    case "response.failed":
                        JsonElement? failure = root.TryGetProperty("response", out var failed) && failed.ValueKind == JsonValueKind.Object &&
                                               failed.TryGetProperty("error", out var failedError) && failedError.ValueKind == JsonValueKind.Object
                            ? failedError
                            : null;
                        throw new TurnFailureException($"Responses request failed: {DescribeError(failure)}");

                    case "error":
                        // The error fields are on the event itself, or under "error".
                        JsonElement error = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
                        throw new TurnFailureException($"Responses stream error: {DescribeError(error)}");

                    default:
                        return null;
                }
            }
        }

        private AIContent? HandleItemDone(JsonElement root)
        {
            if (IsItem(root, "reasoning", out var item))
            {
                // Kept as raw JSON, so the item goes back to the provider with every value unchanged.
                ReasoningItems.Add(item.GetRawText());
                return null;
            }

            if (IsItem(root, "function_call", out item))
            {
                string? arguments = item.TryGetProperty("arguments", out var args)
                    ? args.ValueKind == JsonValueKind.String ? args.GetString() : args.GetRawText()
                    : null;
                Calls.AddDelta(_callIndex++, Text(item, "call_id"), Text(item, "name"), arguments);
                return null;
            }

            if (IsItem(root, "message", out item))
            {
                // The text already streamed as deltas; the finished item only fills in when none arrived for it.
                if (_untrackedTextDelta ||
                    (Text(item, "id") is { } id && _textItemIds.Contains(id)) ||
                    (Number(root, "output_index") is { } index && _textOutputIndexes.Contains((int)index)))
                {
                    return null;
                }

                if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                var text = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object && Text(part, "type") == "output_text")
                    {
                        text.Append(Text(part, "text"));
                    }
                }

                return text.Length > 0 ? new TextContent(text.ToString()) : null;
            }

            return null;
        }

        private void MarkTextDelta(JsonElement root)
        {
            bool tracked = false;
            if (Text(root, "item_id") is { Length: > 0 } itemId)
            {
                _textItemIds.Add(itemId);
                tracked = true;
            }

            if (Number(root, "output_index") is { } index)
            {
                _textOutputIndexes.Add((int)index);
                tracked = true;
            }

            _untrackedTextDelta |= !tracked;
        }

        private void ReadUsage(JsonElement root)
        {
            if (!root.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object ||
                !response.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            long? cached = usage.TryGetProperty("input_tokens_details", out var inputDetails) && inputDetails.ValueKind == JsonValueKind.Object
                ? Number(inputDetails, "cached_tokens")
                : null;
            long? reasoning = usage.TryGetProperty("output_tokens_details", out var outputDetails) && outputDetails.ValueKind == JsonValueKind.Object
                ? Number(outputDetails, "reasoning_tokens")
                : null;

            Usage = new UsageDetails
            {
                InputTokenCount = Number(usage, "input_tokens"),
                OutputTokenCount = Number(usage, "output_tokens"),
                TotalTokenCount = Number(usage, "total_tokens"),
                CachedInputTokenCount = cached,
                ReasoningTokenCount = reasoning
            };
        }

        /// <summary><c>&lt;code&gt;: &lt;message&gt;</c>, with whichever of the two the error names.</summary>
        private string DescribeError(JsonElement? error)
        {
            string? code = null;
            string? message = null;
            if (error is { } e)
            {
                // Some errors name their kind in "type" and have no "code"; the error event's own type is not one.
                code = Clean(Text(e, "code")) ?? (Text(e, "type") is { } type && type != "error" ? Clean(type) : null);
                message = Clean(Text(e, "message"));
            }

            return (code, message) switch
            {
                (not null, not null) => $"{code}: {message}",
                (not null, null) => code,
                (null, not null) => message,
                _ => "no error details"
            };
        }

        /// <summary>Server-provided text for an exception message: no credential, and at most 1000 characters.</summary>
        private string? Clean(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            text = ProtocolClientSupport.Redact(text.Trim(), secret);
            return text.Length > ProtocolClientSupport.MaxErrorBodyChars ? text[..ProtocolClientSupport.MaxErrorBodyChars] : text;
        }

        private static bool IsItem(JsonElement root, string type, out JsonElement item) =>
            root.TryGetProperty("item", out item) && item.ValueKind == JsonValueKind.Object && Text(item, "type") == type;

        private static string? Text(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

        private static long? Number(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long value)
                ? value
                : null;
    }
}
