using System.Net.Http.Headers;
using System.Text.Json;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     Custom <see cref="IChatClient" /> implementation for OpenAI-compatible Chat Completions endpoints.
///     Supports streaming text and reasoning updates, verbatim reasoning replay, tool-call deferral,
///     CallId synthesis, retry before first SSE event, and mid-stream failure aborts (AD-3, AD-4).
///     Streams request the final usage chunk and surface it as one trailing <see cref="UsageContent" /> (AD-5); the
///     <c>streamUsage: false</c> extras flag turns that off. Non-success responses throw with the status and body excerpt.
/// </summary>
public class ChatCompletionsClient : ProtocolChatClient
{
    /// <summary>Profile extras flag: <c>false</c> stops the client from sending <c>stream_options.include_usage</c>.</summary>
    public const string StreamUsageExtra = "streamUsage";

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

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

    private protected override byte[] BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options,
        string effectiveModelId, string origin)
    {
        return JsonSerializer.SerializeToUtf8Bytes(BuildRequestPayload(chatMessages, options, effectiveModelId, true), _jsonOptions);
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

    private Dictionary<string, object?> BuildRequestPayload(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options,
        string effectiveModelId,
        bool isStreaming)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = effectiveModelId,
            ["messages"] = BuildWireMessages(chatMessages, effectiveModelId)
        };

        if (isStreaming)
        {
            payload["stream"] = true;

            // Ask for the final usage chunk (token and cached-token counts) unless the profile opts out.
            if (!IsStreamUsageDisabled())
            {
                payload["stream_options"] = new Dictionary<string, object?> { ["include_usage"] = true };
            }
        }

        // Sampling settings
        var temp = options?.Temperature ?? _profile.Sampling?.Temperature;
        if (temp.HasValue)
        {
            payload["temperature"] = temp.Value;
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

        // Extras into request JSON body (skipping header extras and unsupported types)
        if (_profile.Extras != null)
        {
            foreach (var (key, value) in _profile.Extras)
            {
                if (value == null)
                {
                    continue;
                }

                if (ProtocolClientSupport.IsHeaderExtra(key) || ProtocolClientSupport.IsClientFlagExtra(key))
                {
                    continue;
                }

                if (string.Equals(key, "top_k", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "topK", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryConvertNumber(value, out var num))
                    {
                        payload["top_k"] = num;
                    }
                }
                else if (string.Equals(key, "preserve_thinking", StringComparison.OrdinalIgnoreCase))
                {
                    if (ProtocolClientSupport.TryConvertBool(value, out var b))
                    {
                        payload["preserve_thinking"] = b;
                    }
                }
                else if (string.Equals(key, "parallel_tool_calls", StringComparison.OrdinalIgnoreCase))
                {
                    if (ProtocolClientSupport.TryConvertBool(value, out var b))
                    {
                        payload["parallel_tool_calls"] = b;
                    }
                }
                else if (ProtocolClientSupport.IsSupportedJsonType(value))
                {
                    payload[key] = value;
                }
            }
        }

        // Tools and tool choice
        if (options?.Tools != null && options.Tools.Count > 0)
        {
            var toolsList = new List<object>();
            foreach (var tool in options.Tools)
            {
                if (tool is AIFunction aiFunction)
                {
                    toolsList.Add(new
                    {
                        type = "function",
                        function = new
                        {
                            name = aiFunction.Name,
                            description = aiFunction.Description,
                            parameters = aiFunction.JsonSchema
                        }
                    });
                }
            }

            if (toolsList.Count > 0)
            {
                payload["tools"] = toolsList;

                if (options.ToolMode is AutoChatToolMode)
                {
                    payload["tool_choice"] = "auto";
                }
                else if (options.ToolMode is NoneChatToolMode)
                {
                    payload["tool_choice"] = "none";
                }
                else if (options.ToolMode is RequiredChatToolMode required)
                {
                    if (!string.IsNullOrEmpty(required.RequiredFunctionName))
                    {
                        payload["tool_choice"] = new
                        {
                            type = "function",
                            function = new { name = required.RequiredFunctionName }
                        };
                    }
                    else
                    {
                        payload["tool_choice"] = "required";
                    }
                }
            }
        }

        return payload;
    }

    private List<Dictionary<string, object?>> BuildWireMessages(
        IEnumerable<ChatMessage> chatMessages,
        string targetModelId)
    {
        var wireMessages = new List<Dictionary<string, object?>>();

        foreach (var msg in chatMessages)
        {
            if (msg.Role == ChatRole.System)
            {
                var text = ProtocolClientSupport.ExtractText(msg);
                wireMessages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "system",
                    ["content"] = text
                });
            }
            else if (msg.Role == ChatRole.User)
            {
                var text = ProtocolClientSupport.ExtractText(msg);
                wireMessages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "user",
                    ["content"] = text
                });
            }
            else if (msg.Role == ChatRole.Tool)
            {
                var functionResults = msg.Contents.OfType<FunctionResultContent>().ToList();
                if (functionResults.Count > 0)
                {
                    foreach (var frc in functionResults)
                    {
                        var resultContent = ProtocolClientSupport.ToolResultText(frc);

                        wireMessages.Add(new Dictionary<string, object?>
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = frc.CallId,
                            ["content"] = resultContent
                        });
                    }
                }
                else
                {
                    var text = ProtocolClientSupport.ExtractText(msg);
                    wireMessages.Add(new Dictionary<string, object?>
                    {
                        ["role"] = "tool",
                        ["content"] = text
                    });
                }
            }
            else if (msg.Role == ChatRole.Assistant)
            {
                var assistantEntry = new Dictionary<string, object?>
                {
                    ["role"] = "assistant"
                };

                // Check origin for reasoning replay (AD-3, AD-4)
                var stripReasoning = ShouldStripReasoning(msg, targetModelId);

                // Collect reasoning content
                if (!stripReasoning)
                {
                    var reasoningItems = msg.Contents.OfType<TextReasoningContent>().ToList();
                    if (reasoningItems.Count > 0)
                    {
                        var reasoningText = string.Join(string.Empty, reasoningItems.Select(r => r.Text ?? string.Empty));

                        // Wire field name reasoning_content encapsulated solely within ChatCompletionsClient (AD-3)
                        assistantEntry["reasoning_content"] = reasoningText;
                    }
                }

                // Tool calls
                var toolCalls = msg.Contents.OfType<FunctionCallContent>().ToList();
                if (toolCalls.Count > 0)
                {
                    var wireCalls = new List<object>();
                    foreach (var call in toolCalls)
                    {
                        var argumentsJson = ProtocolClientSupport.ArgumentsJson(call);

                        wireCalls.Add(new
                        {
                            id = call.CallId,
                            type = "function",
                            function = new
                            {
                                name = call.Name,
                                arguments = argumentsJson
                            }
                        });
                    }

                    assistantEntry["tool_calls"] = wireCalls;
                }

                // Text content
                var text = ProtocolClientSupport.ExtractText(msg);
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

                wireMessages.Add(assistantEntry);
            }
            else
            {
                var text = ProtocolClientSupport.ExtractText(msg);
                wireMessages.Add(new Dictionary<string, object?>
                {
                    ["role"] = msg.Role.Value,
                    ["content"] = text
                });
            }
        }

        return wireMessages;
    }

    private bool ShouldStripReasoning(ChatMessage msg, string targetModelId)
    {
        if (msg.AdditionalProperties == null || !msg.AdditionalProperties.TryGetValue("cn.origin", out var originObj))
        {
            return false;
        }

        var originStr = originObj is JsonElement je ? je.GetString() : originObj?.ToString();

        if (string.IsNullOrWhiteSpace(originStr))
        {
            return false;
        }

        var parts = originStr.Split('|');
        if (parts.Length >= 3)
        {
            var originModel = parts[1];
            var originProtocol = parts[2];

            // Stripped only if targeting different model/protocol origin (AD-3)
            if (!string.Equals(originModel, targetModelId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(originProtocol, Protocol, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        var currentOrigin = $"{OriginProvider}|{targetModelId}|{Protocol}";

        return !string.Equals(originStr, currentOrigin, StringComparison.OrdinalIgnoreCase);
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
            var baseUriStr = HttpClient.BaseAddress.AbsoluteUri.TrimEnd('/');

            if (baseUriStr.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return new Uri(baseUriStr, UriKind.Absolute);
            }

            return new Uri(baseUriStr + "/chat/completions", UriKind.Absolute);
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

                return new StreamStep(null, null, true);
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

            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var errorProp))
            {
                throw new TurnFailureException($"SSE server returned error: {errorProp}");
            }

            // Token usage arrives on a chunk of its own (empty choices) with stream_options.include_usage.
            if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
            {
                Usage = ParseUsage(usageProp);
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return StreamStep.None;
            }

            var choice = choices[0];
            ChatFinishReason? chunkFinishReason = null;
            if (choice.TryGetProperty("finish_reason", out var frProp) && frProp.ValueKind == JsonValueKind.String)
            {
                chunkFinishReason = ParseFinishReason(frProp.GetString());
            }

            if (chunkFinishReason != null)
            {
                Terminal = true;
            }

            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                return new StreamStep(null, chunkFinishReason);
            }

            if (chunkFinishReason == null && delta.TryGetProperty("finish_reason", out var dfrProp) && dfrProp.ValueKind == JsonValueKind.String)
            {
                chunkFinishReason = ParseFinishReason(dfrProp.GetString());
                if (chunkFinishReason != null)
                {
                    Terminal = true;
                }
            }

            // Check for reasoning_content (or reasoning)
            string? reasoningDelta = null;
            if (delta.TryGetProperty("reasoning_content", out var rcProp) && rcProp.ValueKind == JsonValueKind.String)
            {
                reasoningDelta = rcProp.GetString();
            }
            else if (delta.TryGetProperty("reasoning", out var rProp) && rProp.ValueKind == JsonValueKind.String)
            {
                reasoningDelta = rProp.GetString();
            }

            // Check for content
            string? contentDelta = null;
            if (delta.TryGetProperty("content", out var cProp) && cProp.ValueKind == JsonValueKind.String)
            {
                contentDelta = cProp.GetString();
            }

            // Accumulate tool calls in memory (never emit partial tool calls during active streaming)
            if (delta.TryGetProperty("tool_calls", out var tcProp) && tcProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var tcElem in tcProp.EnumerateArray())
                {
                    try
                    {
                        Calls.AddDelta(tcElem);
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new TurnFailureException($"SSE stream carried an invalid tool call delta: {ex.Message}", ex);
                    }
                }
            }

            var updateContents = new List<AIContent>();
            if (!string.IsNullOrEmpty(reasoningDelta))
            {
                updateContents.Add(new TextReasoningContent(reasoningDelta));
            }

            if (!string.IsNullOrEmpty(contentDelta))
            {
                updateContents.Add(new TextContent(contentDelta));
            }

            return new StreamStep(updateContents, chunkFinishReason);
        }
    }
}