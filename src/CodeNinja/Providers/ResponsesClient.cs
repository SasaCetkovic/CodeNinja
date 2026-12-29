using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodeNinja.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

// Wire format verified against openai/codex commit afb436df8b70, not the live service.
public sealed class ResponsesClient : ProtocolChatClient
{
    private const string _DefaultChatGptEndpoint = "https://chatgpt.com/backend-api/codex";

    private const string _DefaultApiEndpoint = "https://api.openai.com/v1";

    // This header determines which ChatGPT workspace is billed.
    private const string _AccountIdHeader = "ChatGPT-Account-ID";

    private const string _OriginatorHeader = "originator";

    private const string _SessionIdHeader = "session-id";

    private const string _ParallelToolCallsExtra = "parallel_tool_calls";

    private const string _UserAgent = "codeninja/" + BuildInfo.Version;

    private readonly Func<CancellationToken, Task<ChatGptAccess>>? _access;
    private readonly bool _chatGptAuth;
    private readonly Profile _profile;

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
                $"A profile whose provider has auth '{ProviderDefinition.ChatGptAuth}' needs the ChatGPT sign-in.",
                nameof(access));
        }

        _access = _chatGptAuth ? access : null;
        RequestUri = ResolveRequestUri(profile, _chatGptAuth);

        Metadata = new ChatClientMetadata(Provider, RequestUri.IsAbsoluteUri ? RequestUri : null, ModelId);
    }

    private Uri RequestUri { get; }

    // Keep session-id and prompt_cache_key stable so requests share a prompt cache.
    private string SessionId { get; } = Guid.NewGuid().ToString();

    // The ChatGPT token can change between attempts.
    private protected override async ValueTask<PreparedRequest> PrepareRequestAsync(byte[] body, CancellationToken cancellationToken)
    {
        var access = _access is null ? null : await _access(cancellationToken);
        var secret = access is not null ? access.AccessToken : _profile.ApiKey;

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
        request.Headers.TryAddWithoutValidation("User-Agent", _UserAgent);
        request.Headers.TryAddWithoutValidation(_SessionIdHeader, SessionId);

        // Header extras last, so a profile can replace any of the headers above.
        ProtocolClientSupport.ApplyHeaderExtras(request, _profile, replace: true);

        request.Content = ProtocolClientSupport.JsonContent(body);

        return request;
    }

    private protected override string EffortField => "reasoning";

    private protected override byte[] BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin)
    {
        var (instructions, input) = BuildInput(chatMessages, origin);
        var tools = BuildTools(options);
        var body = new ResponsesRequest
        {
            Model = effectiveModelId,
            Stream = true,
            Instructions = instructions,
            Input = input,
            Tools = tools.Count > 0 ? tools : null,
            ToolChoice = BuildToolChoice(options),
            ParallelToolCalls = true,
            Reasoning = BuildReasoning(),
            Store = false,
            Include = ["reasoning.encrypted_content"],
            PromptCacheKey = SessionId
        };

        AddSampling(body, options);

        // Apply extras last so profiles can override request defaults.
        foreach (var (key, value) in ProtocolClientSupport.BodyExtras(_profile))
        {
            AddBodyExtra(body, key, value);
        }

        RequestRecovery.Apply(options, body.ClearDeclaredProperty, body.Extras);
        return JsonSerializer.SerializeToUtf8Bytes(body, ProvidersJsonContext.Default.ResponsesRequest);
    }

    private ResponsesReasoning BuildReasoning()
    {
        return new ResponsesReasoning(SelectedEffort, "auto");
    }

    private void AddSampling(ResponsesRequest body, ChatOptions? options)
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

        if (options?.MaxOutputTokens is int maxOutputTokens)
        {
            body.MaxOutputTokens = maxOutputTokens;
        }
    }

    private static void AddBodyExtra(ResponsesRequest body, string key, JsonElement value)
    {
        if (string.Equals(key, _ParallelToolCallsExtra, StringComparison.OrdinalIgnoreCase))
        {
            if (ProtocolClientSupport.TryConvertBool(value, out var parallel))
            {
                body.ParallelToolCalls = parallel;
            }
        }
        else
        {
            body.ClearDeclaredProperty(key);
            (body.Extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[key] = value;
        }
    }

    private static RequestInput BuildInput(IEnumerable<ChatMessage> chatMessages, string origin)
    {
        var instructions = new List<string>();
        var input = new List<ResponsesInputItem>();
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

    private static void AddInputItems(List<ResponsesInputItem> input, ChatMessage message, string origin)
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

    private static void AddAssistantItems(List<ResponsesInputItem> input, ChatMessage message, string origin)
    {
        // Encrypted reasoning belongs to its original provider and model. Never substitute readable summaries.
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
            input.Add(new ResponsesFunctionCallItem(call.CallId, call.Name, ProtocolClientSupport.ArgumentsJson(call)));
        }
    }

    private static void AddToolItems(List<ResponsesInputItem> input, ChatMessage message)
    {
        var results = message.Contents.OfType<FunctionResultContent>().ToList();
        foreach (var result in results)
        {
            input.Add(new ResponsesFunctionCallOutputItem(result.CallId, ProtocolClientSupport.ToolResultText(result)));
        }

        // A tool message without results has no call to answer; its text still reaches the model.
        if (results.Count == 0 && ProtocolClientSupport.ExtractText(message) is { Length: > 0 } toolText)
        {
            input.Add(MessageItem("user", "input_text", toolText));
        }
    }

    private static ResponsesMessageItem MessageItem(string role, string contentType, string text)
    {
        return new ResponsesMessageItem(role, [new ResponsesTextContent(contentType, text)]);
    }

    private static void AddReasoningItems(List<ResponsesInputItem> input, string? protectedData)
    {
        if (string.IsNullOrWhiteSpace(protectedData))
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(protectedData);
        }
        catch (JsonException)
        {
            return;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject())
                {
                    fields[property.Name] = property.Value.Clone();
                }

                input.Add(new ResponsesRawItem { Fields = fields });
            }
        }
    }

    private static List<ResponsesTool> BuildTools(ChatOptions? options)
    {
        var tools = new List<ResponsesTool>();

        if (options?.Tools == null)
        {
            return tools;
        }

        foreach (var tool in options.Tools)
        {
            if (tool is AIFunction function)
            {
                tools.Add(new ResponsesTool("function", function.Name, function.Description, Strict: false, function.JsonSchema));
            }
        }

        return tools;
    }

    private static ResponsesToolChoice BuildToolChoice(ChatOptions? options)
    {
        return options?.ToolMode switch
        {
            NoneChatToolMode => new ResponsesToolChoice("none"),
            RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } =>
                new ResponsesToolChoice(new ResponsesNamedToolChoice("function", name)),
            RequiredChatToolMode => new ResponsesToolChoice("required"),
            _ => new ResponsesToolChoice("auto")
        };
    }

    private static Uri ResolveRequestUri(Profile profile, bool chatGptAuth)
    {
        var endpoint = profile.Endpoint;
        var defaultEndpoint = chatGptAuth ? _DefaultChatGptEndpoint : _DefaultApiEndpoint;
        var trimmed = string.IsNullOrWhiteSpace(endpoint) ? defaultEndpoint : endpoint.Trim().TrimEnd('/');

        return trimmed.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? new Uri(trimmed, UriKind.RelativeOrAbsolute)
            : new Uri(trimmed + "/responses", UriKind.RelativeOrAbsolute);
    }

    private sealed class StreamState(string? secret) : ProtocolStreamState(secret)
    {
        private readonly List<string> _reasoningItems = [];

        private readonly HashSet<string> _textItemIds = new(StringComparer.Ordinal);
        private readonly HashSet<int> _textOutputIndexes = [];
        private int _callIndex;
        private ChatFinishReason? _finishReason;
        private bool _untrackedTextDelta;
        private bool _refused;

        public override string UnterminatedMessage =>
            "SSE stream ended without a terminal event (response.completed or response.incomplete).";

        public override string? ProtectedReasoning => _reasoningItems.Count > 0 ? "[" + string.Join(",", _reasoningItems) + "]" : null;

        public override StreamStep Handle(SseEvent item)
        {
            var content = Read(item);

            return Terminal ? new StreamStep(null, _finishReason, Stop: true) : StreamStep.Of(content);
        }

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

            var type = Text(root, "type") ?? item.EventType;
            // Some output (tool arguments, encrypted reasoning, refusals) never yields a live update.
            // Only lifecycle metadata may precede a recoverable prompt rejection.
            BeforeOutput = BeforeOutput && IsBeforeOutput(type, root);
            switch (type)
            {
                case "response.created":
                case "response.queued":
                case "response.in_progress":
                    ReadUsage(root);
                    BeforeOutput &= !HasGeneratedTokens;
                    return null;

                case "response.refusal.delta":
                case "response.refusal.done":
                    _refused = true;
                    return null;

                case "response.content_part.added":
                case "response.content_part.done":
                    _refused |= root.TryGetProperty("part", out var part) && IsRefusal(part);
                    return null;

                case "response.output_text.delta":
                    MarkTextDelta(root);

                    return TextOf(Text(root, "delta"));

                case "response.reasoning_summary_text.delta":
                case "response.reasoning_text.delta":
                    return ReasoningOf(Text(root, "delta"));

                case "response.reasoning_summary_part.added":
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
                    ReadUsage(root);
                    throw Failed(root);

                case "error":
                    ReadUsage(root);
                    throw StreamError(root);

                default:
                    return null;
            }
        }

        private void Complete(JsonElement root)
        {
            ReadUsage(root);
            Terminal = true;
            // Some endpoints omit part deltas and send a refusal only in the completed response.
            if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object &&
                response.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
            {
                _refused |= output.EnumerateArray().Any(ContainsRefusal);
            }

            _finishReason = _refused ? ChatFinishReason.ContentFilter : Calls.HasCalls ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop;
        }

        private static bool IsRefusal(JsonElement part) => part.ValueKind == JsonValueKind.Object && Text(part, "type") == "refusal";

        private static bool ContainsRefusal(JsonElement item) => IsRefusal(item) ||
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array && content.EnumerateArray().Any(IsRefusal);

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

        private static bool IsBeforeOutput(string type, JsonElement root)
        {
            if (type is not ("response.created" or "response.queued" or "response.in_progress" or "response.failed" or "error"))
            {
                return false;
            }

            var source = root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object ? response : root;
            return !source.TryGetProperty("output", out var output) || output.ValueKind == JsonValueKind.Array && output.GetArrayLength() == 0;
        }

        private TurnFailureException Failed(JsonElement root)
        {
            if (root.TryGetProperty("response", out var failed) && failed.ValueKind == JsonValueKind.Object &&
                failed.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                return Rejection(failed, "Responses request failed") ?? new TurnFailureException($"Responses request failed: {DescribeError(error)}");
            }
            return new TurnFailureException("Responses request failed: no error details");
        }

        private TurnFailureException StreamError(JsonElement root)
        {
            var nested = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object;
            return Rejection(root, "Responses stream error") ?? new TurnFailureException($"Responses stream error: {DescribeError(nested ? error : root)}");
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

            if (IsItem(root, "message", out item))
            {
                _refused |= ContainsRefusal(item);
                return MessageText(root, item);
            }

            return null;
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

        private TextContent? MessageText(JsonElement root, JsonElement item)
        {
            // A finished item can repeat text already delivered as deltas.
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
            // An error event need not have the response wrapper used by response.completed/failed.
            var source = root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object ? response : root;
            if (!source.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var cached = usage.TryGetProperty("input_tokens_details", out var inputDetails) && inputDetails.ValueKind == JsonValueKind.Object
                ? Number(inputDetails, "cached_tokens")
                : null;

            ReadBilling(usage, inputDetails);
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

        private string DescribeError(JsonElement? error)
        {
            if (error is not { } e)
            {
                return Describe(null, null);
            }

            // Some errors name their kind in "type" and have no "code"; the error event's own type is not one.
            var code = Clean(Text(e, "code")) ?? (Text(e, "type") is { } type && type != "error" ? Clean(type) : null);
            // A specific code (e.g. invalid_value) need not identify this as an input rejection.
            // Keep the category too, so a rejected function_call_output can roll back safely.
            if (Text(e, "type") == "invalid_request_error" && code != "invalid_request_error")
            {
                code = $"invalid_request_error ({code})";
            }

            return Describe(code, Clean(Text(e, "message")));
        }

        private static bool IsItem(JsonElement root, string type, out JsonElement item)
        {
            return root.TryGetProperty("item", out item) && item.ValueKind == JsonValueKind.Object && Text(item, "type") == type;
        }
    }

    private sealed record RequestInput(string Instructions, List<ResponsesInputItem> Input);
}
