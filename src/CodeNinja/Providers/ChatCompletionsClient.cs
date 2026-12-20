using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     Custom <see cref="IChatClient" /> implementation for OpenAI-compatible Chat Completions endpoints.
///     Supports streaming text and reasoning updates, verbatim reasoning replay, tool-call deferral,
///     CallId synthesis, retry before first SSE event, and mid-stream failure aborts.
///     Streams request the final usage chunk and surface it as one trailing <see cref="UsageContent" />; the
///     <c>streamUsage: false</c> extras flag turns that off. Non-success responses throw with the status and body excerpt.
/// </summary>
public class ChatCompletionsClient : ProtocolChatClient
{
    /// <summary>Profile extras flag: <c>false</c> stops the client from sending <c>stream_options.include_usage</c>.</summary>
    public const string StreamUsageExtra = "streamUsage";

    private readonly Profile _profile;

    public ChatCompletionsClient(
        HttpClient httpClient,
        Profile profile,
        string? provider = null,
        int maxRetries = 3,
        TimeSpan? initialBackoff = null,
        ISet<string>? sessionCallIds = null,
        bool disposeHttpClient = false)
        : base(httpClient, profile, provider, maxRetries, initialBackoff, sessionCallIds, disposeHttpClient)
    {
        _profile = profile;

        Uri? endpointUri = null;
        if (!string.IsNullOrWhiteSpace(profile.Endpoint))
        {
            Uri.TryCreate(profile.Endpoint, UriKind.Absolute, out endpointUri);
        }

        Metadata = new ChatClientMetadata(Provider, endpointUri, ModelId);
    }

    private protected override byte[] BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin)
    {
        var request = BuildRequestPayload(chatMessages, options, effectiveModelId, isStreaming: true);

        return JsonSerializer.SerializeToUtf8Bytes(request, ProvidersJsonContext.Default.ChatCompletionsRequest);
    }

    private protected override ValueTask<PreparedRequest> PrepareRequestAsync(byte[] body, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, GetRequestUri());

        // Accept header for streaming
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        // Authorization header
        var apiKey = _profile.ApiKey;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        // Header extras (session-affinity, x-*, header:*)
        ProtocolClientSupport.ApplyHeaderExtras(request, _profile);

        request.Content = ProtocolClientSupport.JsonContent(body);

        // Provider error texts are quoted as they are: this protocol never cut the key out of them.
        return ValueTask.FromResult(new PreparedRequest(request, null));
    }

    private protected override ProtocolStreamState CreateStreamState(string? secret)
    {
        return new StreamState();
    }

    private ChatCompletionsRequest BuildRequestPayload(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, bool isStreaming)
    {
        var request = new ChatCompletionsRequest
        {
            Model = effectiveModelId,
            Messages = BuildWireMessages(chatMessages, effectiveModelId)
        };

        if (isStreaming)
        {
            AddStreaming(request);
        }

        AddSamplingAndLimits(request, options);
        AddTools(request, options);
        AddBodyExtras(request);

        return request;
    }

    private void AddStreaming(ChatCompletionsRequest request)
    {
        request.Stream = true;

        // Ask for the final usage chunk (token and cached-token counts) unless the profile opts out.
        if (!IsStreamUsageDisabled())
        {
            request.StreamOptions = new ChatCompletionsStreamOptions(IncludeUsage: true);
        }
    }

    /// <summary>The sampling settings, <c>max_tokens</c>, <c>stop</c> and the reasoning effort.</summary>
    private void AddSamplingAndLimits(ChatCompletionsRequest request, ChatOptions? options)
    {
        var temperature = options?.Temperature ?? _profile.Sampling?.Temperature;
        if (temperature.HasValue)
        {
            request.Temperature = temperature.Value;
        }

        var topP = options?.TopP ?? _profile.Sampling?.TopP;
        if (topP.HasValue)
        {
            request.TopP = topP.Value;
        }

        var topK = _profile.Sampling?.TopK;
        if (topK.HasValue)
        {
            request.TopK = JsonValues.FromNumber(topK.Value);
        }

        // Forward MaxOutputTokens and StopSequences
        if (options?.MaxOutputTokens.HasValue == true)
        {
            request.MaxTokens = options.MaxOutputTokens.Value;
        }

        if (options?.StopSequences != null && options.StopSequences.Count > 0)
        {
            request.Stop = options.StopSequences;
        }

        // Reasoning effort
        if (!string.IsNullOrWhiteSpace(_profile.Effort))
        {
            request.ReasoningEffort = _profile.Effort;
        }
    }

    /// <summary>Extras into the request body (header extras and client flags stay out).</summary>
    private void AddBodyExtras(ChatCompletionsRequest request)
    {
        foreach (var (key, value) in ProtocolClientSupport.BodyExtras(_profile))
        {
            AddBodyExtra(request, key, value);
        }
    }

    /// <summary>
    ///     One body extra: <c>top_k</c> (or <c>topK</c>) as a number and <c>preserve_thinking</c> and
    ///     <c>parallel_tool_calls</c> as booleans, each under its wire name and left out when it does not convert; any
    ///     other extra as it is.
    /// </summary>
    private static void AddBodyExtra(ChatCompletionsRequest request, string key, JsonElement value)
    {
        if (string.Equals(key, "top_k", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "topK", StringComparison.OrdinalIgnoreCase))
        {
            if (TryConvertNumber(value, out var number))
            {
                request.TopK = number;
            }
        }
        else if (string.Equals(key, "preserve_thinking", StringComparison.OrdinalIgnoreCase))
        {
            if (ProtocolClientSupport.TryConvertBool(value, out var flag))
            {
                request.PreserveThinking = flag;
            }
        }
        else if (string.Equals(key, "parallel_tool_calls", StringComparison.OrdinalIgnoreCase))
        {
            if (ProtocolClientSupport.TryConvertBool(value, out var flag))
            {
                request.ParallelToolCalls = flag;
            }
        }
        else
        {
            request.ClearDeclaredProperty(key);
            (request.Extras ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal))[key] = value;
        }
    }

    /// <summary>The function tools and, when there are any, the tool choice of the tool mode.</summary>
    private static void AddTools(ChatCompletionsRequest request, ChatOptions? options)
    {
        if (options?.Tools == null || options.Tools.Count == 0)
        {
            return;
        }

        var toolsList = new List<ChatCompletionsTool>();
        foreach (var tool in options.Tools)
        {
            if (tool is AIFunction aiFunction)
            {
                toolsList.Add(new ChatCompletionsTool(
                    "function",
                    new ChatCompletionsFunctionDef(aiFunction.Name, aiFunction.Description, aiFunction.JsonSchema)));
            }
        }

        if (toolsList.Count == 0)
        {
            return;
        }

        request.Tools = toolsList;
        request.ToolChoice = ToolChoice(options.ToolMode);
    }

    /// <summary>The <c>tool_choice</c> of a tool mode; null for a mode that sets none.</summary>
    private static ChatCompletionsToolChoice? ToolChoice(ChatToolMode? toolMode)
    {
        return toolMode switch
        {
            AutoChatToolMode => new ChatCompletionsToolChoice("auto"),
            NoneChatToolMode => new ChatCompletionsToolChoice("none"),
            RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } => new ChatCompletionsToolChoice(
                new ChatCompletionsNamedToolChoice("function", new ChatCompletionsNamedFunction(name))),
            RequiredChatToolMode => new ChatCompletionsToolChoice("required"),
            _ => (ChatCompletionsToolChoice?)null
        };
    }

    private List<ChatCompletionsMessage> BuildWireMessages(IEnumerable<ChatMessage> chatMessages, string targetModelId)
    {
        var wireMessages = new List<ChatCompletionsMessage>();

        foreach (var message in chatMessages)
        {
            if (message.Role == ChatRole.System)
            {
                wireMessages.Add(TextMessage("system", message));
            }
            else if (message.Role == ChatRole.User)
            {
                wireMessages.Add(TextMessage("user", message));
            }
            else if (message.Role == ChatRole.Tool)
            {
                AddToolMessages(wireMessages, message);
            }
            else if (message.Role == ChatRole.Assistant)
            {
                wireMessages.Add(AssistantMessage(message, targetModelId));
            }
            else
            {
                wireMessages.Add(TextMessage(message.Role.Value, message));
            }
        }

        return wireMessages;
    }

    private static ChatCompletionsTextMessage TextMessage(string role, ChatMessage message)
    {
        return new ChatCompletionsTextMessage(role, ProtocolClientSupport.ExtractText(message));
    }

    /// <summary>One <c>tool</c> message per function result; a tool message without results goes as its text.</summary>
    private static void AddToolMessages(List<ChatCompletionsMessage> wireMessages, ChatMessage message)
    {
        var functionResults = message.Contents.OfType<FunctionResultContent>().ToList();
        if (functionResults.Count == 0)
        {
            wireMessages.Add(TextMessage("tool", message));

            return;
        }

        foreach (var result in functionResults)
        {
            wireMessages.Add(new ChatCompletionsToolMessage("tool", result.CallId, ProtocolClientSupport.ToolResultText(result)));
        }
    }

    private ChatCompletionsAssistantMessage AssistantMessage(ChatMessage message, string targetModelId)
    {
        string? reasoningContent = null;
        if (!ShouldStripReasoning(message, targetModelId))
        {
            var reasoningItems = message.Contents.OfType<TextReasoningContent>().ToList();
            if (reasoningItems.Count > 0)
            {
                // Wire field name reasoning_content encapsulated solely within ChatCompletionsClient
                reasoningContent = string.Join(string.Empty, reasoningItems.Select(r => r.Text ?? string.Empty));
            }
        }

        var toolCalls = message.Contents.OfType<FunctionCallContent>().ToList();
        var wireCalls = toolCalls.Count > 0 ? toolCalls.Select(WireToolCall).ToList() : null;

        var text = ProtocolClientSupport.ExtractText(message);
        string? content = !string.IsNullOrEmpty(text)
            ? text
            : toolCalls.Count > 0
                ? null
                : string.Empty;

        return new ChatCompletionsAssistantMessage("assistant", reasoningContent, wireCalls, content);
    }

    private static ChatCompletionsToolCall WireToolCall(FunctionCallContent call)
    {
        return new ChatCompletionsToolCall(
            call.CallId,
            "function",
            new ChatCompletionsToolCallFunction(call.Name, ProtocolClientSupport.ArgumentsJson(call)));
    }

    private bool ShouldStripReasoning(ChatMessage message, string targetModelId)
    {
        if (message.AdditionalProperties == null || !message.AdditionalProperties.TryGetValue("cn.origin", out var stamp))
        {
            return false;
        }

        var origin = stamp is JsonElement element ? element.GetString() : stamp?.ToString();

        if (string.IsNullOrWhiteSpace(origin))
        {
            return false;
        }

        var parts = origin.Split('|');
        if (parts.Length >= 3)
        {
            var originModel = parts[1];
            var originProtocol = parts[2];

            // Stripped only if targeting different model/protocol origin
            if (!string.Equals(originModel, targetModelId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(originProtocol, Protocol, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        var currentOrigin = $"{OriginProvider}|{targetModelId}|{Protocol}";

        return !string.Equals(origin, currentOrigin, StringComparison.OrdinalIgnoreCase);
    }

    private Uri GetRequestUri()
    {
        var endpoint = _profile.Endpoint;
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            var trimmed = endpoint.Trim().TrimEnd('/');

            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return new Uri(trimmed, UriKind.RelativeOrAbsolute);
            }

            return new Uri(trimmed + "/chat/completions", UriKind.RelativeOrAbsolute);
        }

        if (HttpClient.BaseAddress != null)
        {
            var baseUri = HttpClient.BaseAddress.AbsoluteUri.TrimEnd('/');

            if (baseUri.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return new Uri(baseUri, UriKind.Absolute);
            }

            return new Uri(baseUri + "/chat/completions", UriKind.Absolute);
        }

        return new Uri("https://api.openai.com/v1/chat/completions");
    }

    private static ChatFinishReason? ParseFinishReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        return reason.ToLowerInvariant() switch
        {
            "stop" => ChatFinishReason.Stop,
            "length" => ChatFinishReason.Length,
            "tool_calls" or "function_call" => ChatFinishReason.ToolCalls,
            "content_filter" => ChatFinishReason.ContentFilter,
            _ => new ChatFinishReason(reason)
        };
    }

    private bool IsStreamUsageDisabled()
    {
        if (_profile.Extras == null)
        {
            return false;
        }

        foreach (var (key, value) in _profile.Extras)
        {
            if (string.Equals(key, StreamUsageExtra, StringComparison.OrdinalIgnoreCase) &&
                ProtocolClientSupport.TryConvertBool(value, out var enabled) && !enabled)
            {
                return true;
            }
        }

        return false;
    }

    private static UsageDetails ParseUsage(JsonElement usage)
    {
        static long? Count(JsonElement parent, string name)
        {
            return parent.ValueKind == JsonValueKind.Object &&
                   parent.TryGetProperty(name, out var prop) &&
                   prop.ValueKind == JsonValueKind.Number &&
                   prop.TryGetInt64(out var value)
                ? value
                : null;
        }

        var cached = usage.TryGetProperty("prompt_tokens_details", out var promptDetails)
            ? Count(promptDetails, "cached_tokens")
            : null;

        var reasoning = usage.TryGetProperty("completion_tokens_details", out var completionDetails)
            ? Count(completionDetails, "reasoning_tokens")
            : null;

        return new UsageDetails
        {
            InputTokenCount = Count(usage, "prompt_tokens"),
            OutputTokenCount = Count(usage, "completion_tokens"),
            TotalTokenCount = Count(usage, "total_tokens"),
            CachedInputTokenCount = cached,
            ReasoningTokenCount = reasoning
        };
    }

    /// <summary>
    ///     Converts a <c>top_k</c>/<c>topK</c> extra to a normalized JSON number: whole numbers (including floating-point
    ///     tokens such as <c>20.0</c> or <c>1e2</c>) become integer tokens (e.g. <c>20</c>), finite fractional numbers
    ///     stay floating-point tokens, and string values are parsed intentionally with
    ///     <see cref="System.Globalization.CultureInfo.InvariantCulture" /> (rejecting locale-dependent separators and
    ///     non-finite literals like <c>NaN</c>/<c>Infinity</c>).
    /// </summary>
    private static bool TryConvertNumber(JsonElement value, out JsonElement result)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out var l))
            {
                result = JsonValues.FromNumber(l);

                return true;
            }

            if (value.TryGetDouble(out var d) && double.IsFinite(d))
            {
                result = FromNormalizedDouble(d);

                return true;
            }

            result = default;

            return false;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var l))
            {
                result = JsonValues.FromNumber(l);

                return true;
            }

            if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
            {
                result = FromNormalizedDouble(d);

                return true;
            }
        }

        result = default;

        return false;
    }

    private static JsonElement FromNormalizedDouble(double value)
    {
        // Integral finite doubles (such as 20.0 or 1e2) normalize to integer JSON tokens (20, 100).
        if (Math.Truncate(value) == value && value >= long.MinValue && value < 9223372036854775808.0)
        {
            return JsonValues.FromNumber((long)value);
        }

        return JsonValues.FromNumber(value);
    }

    /// <summary>
    ///     Reads chat-completions chunks: reasoning and text deltas stream as they arrive, together with a chunk's finish
    ///     reason; tool-call deltas accumulate; usage arrives on a chunk of its own. A <c>finish_reason</c> or
    ///     <c>[DONE]</c> is the terminal signal, and only <c>[DONE]</c> ends the read, so a usage chunk after the finish
    ///     reason is still read; after the terminal signal a malformed chunk or a broken connection ends the stream
    ///     quietly.
    /// </summary>
    private sealed class StreamState() : ProtocolStreamState(null)
    {
        public override string UnterminatedMessage => "SSE stream ended without a terminal signal ([DONE] or finish_reason).";

        public override StreamStep Handle(SseEvent item)
        {
            if (string.Equals(item.EventType, "error", StringComparison.OrdinalIgnoreCase))
            {
                throw new TurnFailureException($"SSE stream error event received: {item.Text}");
            }

            if (item.IsBlank)
            {
                return StreamStep.None;
            }

            if (item.IsDone)
            {
                Terminal = true;

                return new StreamStep(null, null, Stop: true);
            }

            JsonDocument doc;
            try
            {
                doc = item.Json();
            }
            catch (JsonException ex)
            {
                if (Terminal)
                {
                    return StreamStep.None;
                }

                throw new TurnFailureException($"SSE stream carried a malformed JSON chunk: {ex.Message}", ex);
            }

            return HandleChunk(doc.RootElement);
        }

        private StreamStep HandleChunk(JsonElement root)
        {
            if (root.TryGetProperty("error", out var error))
            {
                throw new TurnFailureException($"SSE server returned error: {error}");
            }

            // Token usage arrives on a chunk of its own (empty choices) with stream_options.include_usage.
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                Usage = ParseUsage(usage);
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return StreamStep.None;
            }

            return HandleChoice(choices[0]);
        }

        private StreamStep HandleChoice(JsonElement choice)
        {
            var finishReason = FinishReasonOf(choice);
            if (finishReason != null)
            {
                Terminal = true;
            }

            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                return new StreamStep(null, finishReason);
            }

            if (finishReason == null)
            {
                finishReason = FinishReasonOf(delta);
                if (finishReason != null)
                {
                    Terminal = true;
                }
            }

            // Check for reasoning_content (or reasoning), then for content
            var reasoningDelta = Text(delta, "reasoning_content") ?? Text(delta, "reasoning");
            var contentDelta = Text(delta, "content");

            // Accumulate tool calls in memory (never emit partial tool calls during active streaming)
            AddToolCallDeltas(delta);

            var updateContents = new List<AIContent>();
            if (!string.IsNullOrEmpty(reasoningDelta))
            {
                updateContents.Add(new TextReasoningContent(reasoningDelta));
            }

            if (!string.IsNullOrEmpty(contentDelta))
            {
                updateContents.Add(new TextContent(contentDelta));
            }

            return new StreamStep(updateContents, finishReason);
        }

        /// <summary>The finish reason a string <c>finish_reason</c> of <paramref name="element" /> names, or null.</summary>
        private static ChatFinishReason? FinishReasonOf(JsonElement element)
        {
            return Text(element, "finish_reason") is { } reason ? ParseFinishReason(reason) : null;
        }

        private void AddToolCallDeltas(JsonElement delta)
        {
            if (!delta.TryGetProperty("tool_calls", out var toolCalls) || toolCalls.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var toolCall in toolCalls.EnumerateArray())
            {
                try
                {
                    Calls.AddDelta(toolCall);
                }
                catch (InvalidDataException ex)
                {
                    throw new TurnFailureException($"SSE stream carried an invalid tool call delta: {ex.Message}", ex);
                }
            }
        }
    }
}