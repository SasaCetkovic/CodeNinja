using System.Buffers;
using System.Net.Http.Headers;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Utilities;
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
        if (!string.IsNullOrWhiteSpace(profile.Provider?.Endpoint))
        {
            Uri.TryCreate(profile.Provider.Endpoint, UriKind.Absolute, out endpointUri);
        }

        Metadata = new ChatClientMetadata(Provider, endpointUri, ModelId);
    }

    private protected override byte[] BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin)
    {
        // The payload holds strings, numbers, booleans, JSON elements, lists and dictionaries, which convert without
        // metadata; an extras value of any other type goes as its text. It is written straight to the body, with the
        // writer's default escaping, without a node tree in between.
        var payload = BuildRequestPayload(chatMessages, options, effectiveModelId, isStreaming: true);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            JsonFreeForm.WriteTo(writer, payload, unknownAsText: true);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private protected override ValueTask<PreparedRequest> PrepareRequestAsync(byte[] body, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, GetRequestUri());

        // Accept header for streaming
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        // Authorization header
        var apiKey = _profile.ApiKey ?? _profile.Provider?.ApiKey;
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

    private Dictionary<string, object?> BuildRequestPayload(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, bool isStreaming)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = effectiveModelId,
            ["messages"] = BuildWireMessages(chatMessages, effectiveModelId)
        };

        if (isStreaming)
        {
            AddStreaming(payload);
        }

        AddSamplingAndLimits(payload, options);
        AddBodyExtras(payload);
        AddTools(payload, options);

        return payload;
    }

    private void AddStreaming(Dictionary<string, object?> payload)
    {
        payload["stream"] = true;

        // Ask for the final usage chunk (token and cached-token counts) unless the profile opts out.
        if (!IsStreamUsageDisabled())
        {
            payload["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true };
        }
    }

    /// <summary>The sampling settings, <c>max_tokens</c>, <c>stop</c> and the reasoning effort.</summary>
    private void AddSamplingAndLimits(Dictionary<string, object?> payload, ChatOptions? options)
    {
        var temperature = options?.Temperature ?? _profile.Sampling?.Temperature;
        if (temperature.HasValue)
        {
            payload["temperature"] = temperature.Value;
        }

        var topP = options?.TopP ?? _profile.Sampling?.TopP;
        if (topP.HasValue)
        {
            payload["top_p"] = topP.Value;
        }

        var topK = _profile.Sampling?.TopK;
        if (topK.HasValue)
        {
            payload["top_k"] = topK.Value;
        }

        // Forward MaxOutputTokens and StopSequences
        if (options?.MaxOutputTokens.HasValue == true)
        {
            payload["max_tokens"] = options.MaxOutputTokens.Value;
        }

        if (options?.StopSequences != null && options.StopSequences.Count > 0)
        {
            payload["stop"] = options.StopSequences;
        }

        // Reasoning effort
        if (!string.IsNullOrWhiteSpace(_profile.ReasoningEffort))
        {
            payload["reasoning_effort"] = _profile.ReasoningEffort;
        }
    }

    /// <summary>Extras into the request body (header extras, client flags and unsupported types stay out).</summary>
    private void AddBodyExtras(Dictionary<string, object?> payload)
    {
        foreach (var (key, value) in ProtocolClientSupport.BodyExtras(_profile))
        {
            AddBodyExtra(payload, key, value);
        }
    }

    /// <summary>
    ///     One body extra: <c>top_k</c> (or <c>topK</c>) as a number and <c>preserve_thinking</c> and
    ///     <c>parallel_tool_calls</c> as booleans, each under its wire name and left out when it does not convert; any
    ///     other extra of a supported JSON type as it is.
    /// </summary>
    private static void AddBodyExtra(Dictionary<string, object?> payload, string key, object value)
    {
        if (string.Equals(key, "top_k", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, "topK", StringComparison.OrdinalIgnoreCase))
        {
            if (TryConvertNumber(value, out var number))
            {
                payload["top_k"] = number;
            }
        }
        else if (string.Equals(key, "preserve_thinking", StringComparison.OrdinalIgnoreCase))
        {
            AddBoolExtra(payload, "preserve_thinking", value);
        }
        else if (string.Equals(key, "parallel_tool_calls", StringComparison.OrdinalIgnoreCase))
        {
            AddBoolExtra(payload, "parallel_tool_calls", value);
        }
        else if (ProtocolClientSupport.IsSupportedJsonType(value))
        {
            payload[key] = value;
        }
    }

    private static void AddBoolExtra(Dictionary<string, object?> payload, string name, object value)
    {
        if (ProtocolClientSupport.TryConvertBool(value, out var flag))
        {
            payload[name] = flag;
        }
    }

    /// <summary>The function tools and, when there are any, the tool choice of the tool mode.</summary>
    private static void AddTools(Dictionary<string, object?> payload, ChatOptions? options)
    {
        if (options?.Tools == null || options.Tools.Count == 0)
        {
            return;
        }

        var toolsList = new List<object>();
        foreach (var tool in options.Tools)
        {
            if (tool is AIFunction aiFunction)
            {
                toolsList.Add(new Dictionary<string, object?>
                {
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object?>
                    {
                        ["name"] = aiFunction.Name,
                        ["description"] = aiFunction.Description,
                        ["parameters"] = aiFunction.JsonSchema
                    }
                });
            }
        }

        if (toolsList.Count == 0)
        {
            return;
        }

        payload["tools"] = toolsList;
        if (ToolChoice(options.ToolMode) is { } toolChoice)
        {
            payload["tool_choice"] = toolChoice;
        }
    }

    /// <summary>The <c>tool_choice</c> of a tool mode; null for a mode that sets none.</summary>
    private static object? ToolChoice(ChatToolMode? toolMode)
    {
        return toolMode switch
        {
            AutoChatToolMode => "auto",
            NoneChatToolMode => "none",
            RequiredChatToolMode { RequiredFunctionName: { Length: > 0 } name } => new Dictionary<string, object?>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?> { ["name"] = name }
            },
            RequiredChatToolMode => "required",
            _ => null
        };
    }

    private List<Dictionary<string, object?>> BuildWireMessages(IEnumerable<ChatMessage> chatMessages, string targetModelId)
    {
        var wireMessages = new List<Dictionary<string, object?>>();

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

    private static Dictionary<string, object?> TextMessage(string role, ChatMessage message)
    {
        return new Dictionary<string, object?>
        {
            ["role"] = role,
            ["content"] = ProtocolClientSupport.ExtractText(message)
        };
    }

    /// <summary>One <c>tool</c> message per function result; a tool message without results goes as its text.</summary>
    private static void AddToolMessages(List<Dictionary<string, object?>> wireMessages, ChatMessage message)
    {
        var functionResults = message.Contents.OfType<FunctionResultContent>().ToList();
        if (functionResults.Count == 0)
        {
            wireMessages.Add(TextMessage("tool", message));

            return;
        }

        foreach (var result in functionResults)
        {
            wireMessages.Add(new Dictionary<string, object?>
            {
                ["role"] = "tool",
                ["tool_call_id"] = result.CallId,
                ["content"] = ProtocolClientSupport.ToolResultText(result)
            });
        }
    }

    private Dictionary<string, object?> AssistantMessage(ChatMessage message, string targetModelId)
    {
        var assistantEntry = new Dictionary<string, object?>
        {
            ["role"] = "assistant"
        };

        // Check origin for reasoning replay
        var stripReasoning = ShouldStripReasoning(message, targetModelId);

        // Collect reasoning content
        if (!stripReasoning)
        {
            var reasoningItems = message.Contents.OfType<TextReasoningContent>().ToList();
            if (reasoningItems.Count > 0)
            {
                var reasoningText = string.Join(string.Empty, reasoningItems.Select(r => r.Text ?? string.Empty));

                // Wire field name reasoning_content encapsulated solely within ChatCompletionsClient
                assistantEntry["reasoning_content"] = reasoningText;
            }
        }

        // Tool calls
        var toolCalls = message.Contents.OfType<FunctionCallContent>().ToList();
        if (toolCalls.Count > 0)
        {
            assistantEntry["tool_calls"] = toolCalls.Select(WireToolCall).ToList();
        }

        // Text content
        var text = ProtocolClientSupport.ExtractText(message);
        if (!string.IsNullOrEmpty(text))
        {
            assistantEntry["content"] = text;
        }
        else if (toolCalls.Count > 0)
        {
            assistantEntry["content"] = null;
        }
        else
        {
            assistantEntry["content"] = string.Empty;
        }

        return assistantEntry;
    }

    private static Dictionary<string, object?> WireToolCall(FunctionCallContent call)
    {
        return new Dictionary<string, object?>
        {
            ["id"] = call.CallId,
            ["type"] = "function",
            ["function"] = new Dictionary<string, object?>
            {
                ["name"] = call.Name,
                ["arguments"] = ProtocolClientSupport.ArgumentsJson(call)
            }
        };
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
        var endpoint = _profile.Provider?.Endpoint;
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
                value != null && ProtocolClientSupport.TryConvertBool(value, out var enabled) && !enabled)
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

    private static bool TryConvertNumber(object value, out object result)
    {
        if (value is int or long or double or float or decimal)
        {
            result = value;

            return true;
        }

        if (value is JsonElement je && je.ValueKind == JsonValueKind.Number)
        {
            if (je.TryGetInt64(out var l))
            {
                result = l;

                return true;
            }

            if (je.TryGetDouble(out var d))
            {
                result = d;

                return true;
            }
        }

        if (int.TryParse(value?.ToString(), out var i))
        {
            result = i;

            return true;
        }

        if (double.TryParse(value?.ToString(), out var dbl))
        {
            result = dbl;

            return true;
        }

        result = 0;

        return false;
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