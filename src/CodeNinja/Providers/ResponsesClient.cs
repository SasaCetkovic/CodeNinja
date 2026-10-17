using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     Custom <see cref="IChatClient" /> for the Responses protocol in the Codex request format, selected by
///     the profile value <c>protocol: "responses"</c>. It is the single owner of that wire format, verified against the
///     openai/codex <c>main</c> source on 2026-10-04 (commit <c>afb436df8b70</c>) and not yet against the live service.
///     With <c>provider.auth: "chatgpt"</c> every attempt is signed with the ChatGPT sign-in; otherwise with the profile's
///     API key. It keeps the protocol-client contract: text and reasoning stream as updates, tool calls are emitted
///     complete at the end of the stream, each attempt has a fresh <c>MessageId</c>, call ids are unique in the session,
///     and a request is retried only before its first SSE event. Encrypted reasoning items travel as one opaque JSON array
///     in <see cref="TextReasoningContent.ProtectedData" /> and are sent back unchanged to the same origin only;
///     readable reasoning text is never sent.
/// </summary>
public sealed class ResponsesClient : ProtocolChatClient
{
    /// <summary>The endpoint of a profile with the ChatGPT sign-in and no <c>provider.endpoint</c>.</summary>
    private const string _DefaultChatGptEndpoint = "https://chatgpt.com/backend-api/codex";

    /// <summary>The endpoint of an API-key profile with no <c>provider.endpoint</c>.</summary>
    private const string _DefaultApiEndpoint = "https://api.openai.com/v1";

    /// <summary>The header that names the ChatGPT account (workspace) a request is billed to.</summary>
    private const string _AccountIdHeader = "ChatGPT-Account-ID";

    private const string _OriginatorHeader = "originator";

    /// <summary>The header that carries <see cref="SessionId" />.</summary>
    private const string _SessionIdHeader = "session-id";

    private const string _ParallelToolCallsExtra = "parallel_tool_calls";

    private static readonly string _userAgent = "codeninja/" + ProductVersion();
    private readonly Func<CancellationToken, Task<ChatGptAccess>>? _access;
    private readonly bool _chatGptAuth;
    private readonly Profile _profile;

    /// <param name="httpClient">The transport; disposed with the client when <paramref name="disposeHttpClient" /> is set.</param>
    /// <param name="profile">The profile; its <c>provider.auth</c> decides how requests are signed.</param>
    /// <param name="access">
    ///     The ChatGPT sign-in (<see cref="ChatGptSignIn.GetAccessAsync" />), asked before every
    ///     attempt. Required for a profile with <c>provider.auth: "chatgpt"</c> and ignored for any other.
    /// </param>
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
        : base(httpClient, profile, null, maxRetries, initialBackoff, sessionCallIds, disposeHttpClient)
    {
        _profile = profile;
        _chatGptAuth = ProtocolClientSupport.UsesChatGptSignIn(profile);

        if (_chatGptAuth && access == null)
        {
            throw new ArgumentException(
                $"A profile with provider.auth '{ProviderSettings.ChatGptAuth}' needs the ChatGPT sign-in.",
                nameof(access));
        }

        _access = _chatGptAuth ? access : null;
        RequestUri = ResolveRequestUri(profile, _chatGptAuth);

        Metadata = new ChatClientMetadata(Provider, RequestUri.IsAbsoluteUri ? RequestUri : null, ModelId);
    }

    /// <summary>The URL every request is posted to.</summary>
    private Uri RequestUri { get; }

    /// <summary>
    ///     One GUID per client instance, sent as the <c>session-id</c> header and as <c>prompt_cache_key</c>, so the
    ///     requests of one client share a prompt cache.
    /// </summary>
    private string SessionId { get; } = Guid.NewGuid().ToString();

    /// <summary>
    ///     Signs each attempt: the ChatGPT sign-in is asked again (a <see cref="ChatGptSignInException" /> fails the turn
    ///     with its own message), otherwise the profile's API key is used.
    /// </summary>
    private protected override async ValueTask<PreparedRequest> PrepareRequestAsync(byte[] body, CancellationToken cancellationToken)
    {
        var access = _access is null ? null : await _access(cancellationToken);
        var secret = access is not null ? access.AccessToken : _profile.ApiKey ?? _profile.Provider?.ApiKey;

        return new PreparedRequest(CreateHttpRequestMessage(body, access, secret), secret);
    }

    private protected override string? FailureHint(HttpStatusCode statusCode)
    {
        return _chatGptAuth && statusCode == HttpStatusCode.Unauthorized ? ChatGptSignIn.LoginHint : null;
    }

    private protected override ProtocolStreamState CreateStreamState(string? secret)
    {
        return new StreamState(secret);
    }

    private HttpRequestMessage CreateHttpRequestMessage(byte[] body, ChatGptAccess? access, string? secret)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, RequestUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (!string.IsNullOrWhiteSpace(secret))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }

        if (!string.IsNullOrWhiteSpace(access?.AccountId))
        {
            request.Headers.TryAddWithoutValidation(_AccountIdHeader, access.AccountId);
        }

        request.Headers.TryAddWithoutValidation(_OriginatorHeader, ChatGptOAuth.Originator);
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        request.Headers.TryAddWithoutValidation(_SessionIdHeader, SessionId);

        // Header extras last, so a profile can replace any of the headers above.
        ProtocolClientSupport.ApplyHeaderExtras(request, _profile, replace: true);

        request.Content = ProtocolClientSupport.JsonContent(body);

        return request;
    }

    private protected override byte[] BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin)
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
        body[_ParallelToolCallsExtra] = true;
        body["reasoning"] = BuildReasoning();
        body["store"] = false;
        body["include"] = new JsonArray("reasoning.encrypted_content");
        body["prompt_cache_key"] = SessionId;
        AddSampling(body, options);

        // Body extras last: one with the name of a field above replaces it. Header extras and client flags stay out.
        foreach (var (key, value) in ProtocolClientSupport.BodyExtras(_profile))
        {
            AddBodyExtra(body, key, value);
        }

        return JsonSerializer.SerializeToUtf8Bytes(body);
    }

    private JsonObject BuildReasoning()
    {
        var reasoning = new JsonObject();
        if (!string.IsNullOrWhiteSpace(_profile.ReasoningEffort))
        {
            reasoning["effort"] = _profile.ReasoningEffort;
        }

        reasoning["summary"] = "auto";

        return reasoning;
    }

    /// <summary>The temperature, <c>top_p</c> and <c>max_output_tokens</c>.</summary>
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

        if (options?.MaxOutputTokens is int maxOutputTokens)
        {
            body["max_output_tokens"] = maxOutputTokens;
        }
    }

    /// <summary>
    ///     One body extra: <c>parallel_tool_calls</c> as a boolean, left out when it does not convert; any other extra of a
    ///     supported JSON type as it is.
    /// </summary>
    private static void AddBodyExtra(JsonObject body, string key, object value)
    {
        if (string.Equals(key, _ParallelToolCallsExtra, StringComparison.OrdinalIgnoreCase))
        {
            if (ProtocolClientSupport.TryConvertBool(value, out var parallel))
            {
                body[_ParallelToolCallsExtra] = parallel;
            }
        }
        else if (ProtocolClientSupport.IsSupportedJsonType(value))
        {
            body[key] = JsonSerializer.SerializeToNode(value);
        }
    }

    /// <summary>
    ///     The system messages before the first other message become <c>instructions</c>; everything after becomes
    ///     <c>input</c> items in transcript order.
    /// </summary>
    private static RequestInput BuildInput(IEnumerable<ChatMessage> chatMessages, string origin)
    {
        var instructions = new List<string>();
        var input = new JsonArray();
        var leadingSystem = true;

        foreach (var message in chatMessages)
        {
            if (message.Role != ChatRole.System)
            {
                leadingSystem = false;
                AddInputItems(input, message, origin);
            }
            else if (leadingSystem)
            {
                instructions.Add(ProtocolClientSupport.ExtractText(message));
            }
            else
            {
                // A system message later in the transcript cannot change the instructions; it is a developer message.
                input.Add(MessageItem("developer", "input_text", ProtocolClientSupport.ExtractText(message)));
            }
        }

        return new RequestInput(string.Join("\n\n", instructions.Where(t => t.Length > 0)), input);
    }

    /// <summary>The input items of a message that is not a system message.</summary>
    private static void AddInputItems(JsonArray input, ChatMessage message, string origin)
    {
        if (message.Role == ChatRole.User)
        {
            input.Add(MessageItem("user", "input_text", ProtocolClientSupport.ExtractText(message)));
        }
        else if (message.Role == ChatRole.Assistant)
        {
            AddAssistantItems(input, message, origin);
        }
        else if (message.Role == ChatRole.Tool)
        {
            AddToolItems(input, message);
        }
        else
        {
            input.Add(MessageItem(message.Role.Value, "input_text", ProtocolClientSupport.ExtractText(message)));
        }
    }

    private static void AddAssistantItems(JsonArray input, ChatMessage message, string origin)
    {
        // Encrypted reasoning first, and only back to the origin that produced it. Readable reasoning
        // text is never sent on this protocol.
        if (ProtocolClientSupport.HasOrigin(message, origin))
        {
            foreach (var reasoning in message.Contents.OfType<TextReasoningContent>())
            {
                AddReasoningItems(input, reasoning.ProtectedData);
            }
        }

        var text = ProtocolClientSupport.ExtractText(message);
        if (!string.IsNullOrEmpty(text))
        {
            input.Add(MessageItem("assistant", "output_text", text));
        }

        foreach (var call in message.Contents.OfType<FunctionCallContent>())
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

    private static void AddToolItems(JsonArray input, ChatMessage message)
    {
        var results = message.Contents.OfType<FunctionResultContent>().ToList();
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
        if (results.Count == 0 && ProtocolClientSupport.ExtractText(message) is { Length: > 0 } toolText)
        {
            input.Add(MessageItem("user", "input_text", toolText));
        }
    }

    private static JsonObject MessageItem(string role, string contentType, string text)
    {
        return new JsonObject
        {
            ["type"] = "message",
            ["role"] = role,
            ["content"] = new JsonArray(new JsonObject { ["type"] = contentType, ["text"] = text })
        };
    }

    /// <summary>
    ///     Puts each reasoning item of <paramref name="protectedData" /> (the JSON array this client emitted) into
    ///     <paramref name="input" /> with its value unchanged. Data that is not such an array is left out.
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

    private static JsonNode? BuildToolChoice(ChatOptions? options)
    {
        return options?.ToolMode switch
        {
            NoneChatToolMode => "none",
            RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } =>
                new JsonObject { ["type"] = "function", ["name"] = name },
            RequiredChatToolMode => "required",
            _ => "auto"
        };
    }

    private static Uri ResolveRequestUri(Profile profile, bool chatGptAuth)
    {
        var endpoint = profile.Provider?.Endpoint;
        var defaultEndpoint = chatGptAuth ? _DefaultChatGptEndpoint : _DefaultApiEndpoint;
        var trimmed = string.IsNullOrWhiteSpace(endpoint) ? defaultEndpoint : endpoint.Trim().TrimEnd('/');

        return trimmed.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? new Uri(trimmed, UriKind.RelativeOrAbsolute)
            : new Uri(trimmed + "/responses", UriKind.RelativeOrAbsolute);
    }

    private static string ProductVersion()
    {
        var assembly = typeof(ResponsesClient).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            // The build appends "+<commit>"; the release version is the part before it.
            var plus = informational.IndexOf('+');

            return plus < 0 ? informational : informational[..plus];
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    /// <summary>
    ///     Reads Responses events: text and reasoning deltas stream as they arrive, finished items fill in reasoning and
    ///     calls, and <c>response.completed</c> or an acceptable <c>response.incomplete</c> is the terminal event that ends
    ///     the read.
    /// </summary>
    private sealed class StreamState(string? secret) : ProtocolStreamState(secret)
    {
        /// <summary>The raw JSON of each <c>reasoning</c> output item, in stream order.</summary>
        private readonly List<string> _reasoningItems = [];

        private readonly HashSet<string> _textItemIds = new(StringComparer.Ordinal);
        private readonly HashSet<int> _textOutputIndexes = [];
        private int _callIndex;
        private ChatFinishReason? _finishReason;
        private bool _untrackedTextDelta;

        public override string UnterminatedMessage =>
            "SSE stream ended without a terminal event (response.completed or response.incomplete).";

        /// <summary>Every reasoning item as one opaque JSON array, which goes back unchanged to the same origin.</summary>
        public override string? ProtectedReasoning => _reasoningItems.Count > 0 ? "[" + string.Join(",", _reasoningItems) + "]" : null;

        /// <summary>A terminal event yields the finish reason and ends the read.</summary>
        public override StreamStep Handle(SseEvent item)
        {
            var content = Read(item);

            return Terminal ? new StreamStep(null, _finishReason, Stop: true) : StreamStep.Of(content);
        }

        /// <exception cref="TurnFailureException">The event is a failure, or its data is not JSON.</exception>
        private AIContent? Read(SseEvent item)
        {
            if (item.IsBlank || item.IsDone)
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
                case "response.output_text.delta":
                    MarkTextDelta(root);

                    return TextOf(Text(root, "delta"));

                case "response.reasoning_summary_text.delta":
                case "response.reasoning_text.delta":
                    return ReasoningOf(Text(root, "delta"));

                case "response.reasoning_summary_part.added":
                    // A blank line between the parts of a reasoning summary.
                    return Number(root, "summary_index") > 0 ? new TextReasoningContent("\n\n") : null;

                case "response.output_item.added":
                    // An empty reasoning update starts the loop's thinking timer before any summary text arrives.
                    return IsItem(root, "reasoning", out _) ? new TextReasoningContent(string.Empty) : null;

                case "response.output_item.done":
                    return HandleItemDone(root);

                case "response.completed":
                    Complete(root);

                    return null;

                case "response.incomplete":
                    Incomplete(root);

                    return null;

                case "response.failed":
                    throw Failed(root);

                case "error":
                    throw StreamError(root);

                default:
                    return null;
            }
        }

        private void Complete(JsonElement root)
        {
            ReadUsage(root);
            Terminal = true;
            _finishReason = Calls.HasCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop;
        }

        /// <summary>An incomplete response that hit the output limit or the content filter ends the read; any other fails the turn.</summary>
        private void Incomplete(JsonElement root)
        {
            ReadUsage(root);
            var reason = root.TryGetProperty("response", out var incomplete) && incomplete.ValueKind == JsonValueKind.Object &&
                         incomplete.TryGetProperty("incomplete_details", out var details) && details.ValueKind == JsonValueKind.Object
                ? Text(details, "reason")
                : null;

            _finishReason = reason switch
            {
                "max_output_tokens" => ChatFinishReason.Length,
                "content_filter" => ChatFinishReason.ContentFilter,
                _ => throw new TurnFailureException($"Responses stream ended incomplete: {Clean(reason) ?? "no reason given"}")
            };

            Terminal = true;
        }

        private TurnFailureException Failed(JsonElement root)
        {
            JsonElement? failure = root.TryGetProperty("response", out var failed) && failed.ValueKind == JsonValueKind.Object &&
                                   failed.TryGetProperty("error", out var failedError) && failedError.ValueKind == JsonValueKind.Object
                ? failedError
                : null;

            return new TurnFailureException($"Responses request failed: {DescribeError(failure)}");
        }

        private TurnFailureException StreamError(JsonElement root)
        {
            // The error fields are on the event itself, or under "error".
            var error = root.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;

            return new TurnFailureException($"Responses stream error: {DescribeError(error)}");
        }

        private AIContent? HandleItemDone(JsonElement root)
        {
            if (IsItem(root, "reasoning", out var item))
            {
                // Kept as raw JSON, so the item goes back to the provider with every value unchanged.
                _reasoningItems.Add(item.GetRawText());

                return null;
            }

            if (IsItem(root, "function_call", out item))
            {
                AddCall(item);

                return null;
            }

            return IsItem(root, "message", out item) ? MessageText(root, item) : null;
        }

        private void AddCall(JsonElement item)
        {
            string? arguments = null;
            if (item.TryGetProperty("arguments", out var value))
            {
                arguments = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
            }

            Calls.AddDelta(_callIndex++, Text(item, "call_id"), Text(item, "name"), arguments);
        }

        /// <summary>The text of a finished message item, unless it already streamed as deltas.</summary>
        private TextContent? MessageText(JsonElement root, JsonElement item)
        {
            // The text already streamed as deltas; the finished item only fills in when none arrived for it.
            if (StreamedAsDeltas(root, item))
            {
                return null;
            }

            if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return TextOf(OutputText(content));
        }

        private bool StreamedAsDeltas(JsonElement root, JsonElement item)
        {
            return _untrackedTextDelta ||
                   (Text(item, "id") is { } id && _textItemIds.Contains(id)) ||
                   (Number(root, "output_index") is { } index && _textOutputIndexes.Contains((int)index));
        }

        /// <summary>The <c>output_text</c> parts of a message's content, joined.</summary>
        private static string OutputText(JsonElement content)
        {
            var text = new StringBuilder();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && Text(part, "type") == "output_text")
                {
                    text.Append(Text(part, "text"));
                }
            }

            return text.ToString();
        }

        private void MarkTextDelta(JsonElement root)
        {
            var tracked = false;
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

            var cached = usage.TryGetProperty("input_tokens_details", out var inputDetails) && inputDetails.ValueKind == JsonValueKind.Object
                ? Number(inputDetails, "cached_tokens")
                : null;

            var reasoning = usage.TryGetProperty("output_tokens_details", out var outputDetails) && outputDetails.ValueKind == JsonValueKind.Object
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
            if (error is not { } e)
            {
                return Describe(null, null);
            }

            // Some errors name their kind in "type" and have no "code"; the error event's own type is not one.
            var code = Clean(Text(e, "code")) ?? (Text(e, "type") is { } type && type != "error" ? Clean(type) : null);

            return Describe(code, Clean(Text(e, "message")));
        }

        private static bool IsItem(JsonElement root, string type, out JsonElement item)
        {
            return root.TryGetProperty("item", out item) && item.ValueKind == JsonValueKind.Object && Text(item, "type") == type;
        }
    }

    /// <summary>A request's <c>instructions</c> and its <c>input</c> items.</summary>
    private sealed record RequestInput(string Instructions, JsonArray Input);
}
