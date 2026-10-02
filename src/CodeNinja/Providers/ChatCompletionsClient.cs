using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
/// Custom <see cref="IChatClient"/> implementation for OpenAI-compatible Chat Completions endpoints.
/// Supports streaming text and reasoning updates, verbatim reasoning replay, tool-call deferral,
/// CallId synthesis, retry before first SSE event, and mid-stream failure aborts (AD-3, AD-4).
/// Streams request the final usage chunk and surface it as one trailing <see cref="UsageContent"/> (AD-5); the
/// <c>streamUsage: false</c> extras flag turns that off. Non-success responses throw with the status and body excerpt.
/// </summary>
public class ChatCompletionsClient : IChatClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly Profile _profile;
    private readonly string _provider;
    private readonly string _originProvider;
    private readonly string _modelId;
    private readonly string _protocol;
    private readonly int _maxRetries;
    private readonly TimeSpan _initialBackoff;
    private readonly ISet<string> _sessionCallIds;
    private readonly bool _disposeHttpClient;

    public ChatClientMetadata Metadata { get; }
    public string Provider => _provider;
    public string ModelId => _modelId;
    public string Protocol => _protocol;
    public ISet<string> SessionCallIds => _sessionCallIds;

    public ChatCompletionsClient(
        HttpClient httpClient,
        Profile profile,
        string? provider = null,
        int maxRetries = 3,
        TimeSpan? initialBackoff = null,
        ISet<string>? sessionCallIds = null,
        bool disposeHttpClient = false)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _provider = ResolveProvider(profile, provider);
        _originProvider = ResolveOriginProvider(profile, _provider);
        _modelId = profile.ModelId ?? "default";
        _protocol = string.IsNullOrWhiteSpace(profile.Protocol) ? "chat-completions" : profile.Protocol;
        _maxRetries = maxRetries >= 0 ? maxRetries : 3;
        _initialBackoff = initialBackoff ?? TimeSpan.FromMilliseconds(50);
        _sessionCallIds = sessionCallIds ?? new HashSet<string>(StringComparer.Ordinal);
        _disposeHttpClient = disposeHttpClient;

        Uri? endpointUri = null;
        if (!string.IsNullOrWhiteSpace(profile.Provider?.Endpoint))
        {
            Uri.TryCreate(profile.Provider.Endpoint, UriKind.Absolute, out endpointUri);
        }

        Metadata = new ChatClientMetadata(_provider, endpointUri, _modelId);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);

        string effectiveModelId = options?.ModelId ?? _modelId;
        string origin = $"{_originProvider}|{effectiveModelId}|{_protocol}";

        HttpResponseMessage? response = null;
        int attempt = 0;
        string attemptMessageId = $"msg_{Guid.NewGuid():N}";

        while (true)
        {
            attempt++;
            attemptMessageId = $"msg_{Guid.NewGuid():N}";

            using var request = CreateHttpRequestMessage(chatMessages, options, effectiveModelId, isStreaming: true);

            HttpResponseMessage res;
            try
            {
                res = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt <= _maxRetries)
            {
                await Task.Delay(GetBackoff(attempt), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (IsTransientStatusCode(res.StatusCode))
            {
                if (attempt <= _maxRetries)
                {
                    var retryAfter = res.Headers.RetryAfter;
                    res.Dispose();
                    await Task.Delay(GetBackoff(attempt, retryAfter), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Retries exhausted.
                await ThrowForStatusAsync(res, cancellationToken).ConfigureAwait(false);
            }

            if (!res.IsSuccessStatusCode)
            {
                await ThrowForStatusAsync(res, cancellationToken).ConfigureAwait(false);
            }

            response = res;
            break;
        }

        using (response)
        await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            var parser = SseParser.Create(stream);
            bool sseEventReceived = false;
            bool terminalSignalReceived = false;
            var toolAccumulator = new ToolCallAccumulator();
            UsageDetails? usage = null;

            var enumerator = parser.EnumerateAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            try
            {
                while (true)
                {
                    bool moveNext;
                    try
                    {
                        moveNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (sseEventReceived && ex is not OperationCanceledException)
                    {
                        if (terminalSignalReceived)
                        {
                            break;
                        }

                        throw new TurnFailureException("SSE stream interrupted after first event was received.", ex);
                    }

                    if (!moveNext)
                    {
                        break;
                    }

                    var item = enumerator.Current;
                    sseEventReceived = true;

                    string data = item.Data;
                    if (string.Equals(item.EventType, "error", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new TurnFailureException($"SSE stream error event received: {data}");
                    }

                    if (string.IsNullOrWhiteSpace(data))
                    {
                        continue;
                    }

                    if (string.Equals(data.Trim(), "[DONE]", StringComparison.Ordinal))
                    {
                        terminalSignalReceived = true;
                        break;
                    }

                    JsonDocument doc;
                    try
                    {
                        doc = JsonDocument.Parse(data);
                    }
                    catch (JsonException ex)
                    {
                        if (terminalSignalReceived)
                        {
                            continue;
                        }

                        throw new TurnFailureException($"SSE stream carried a malformed JSON chunk: {ex.Message}", ex);
                    }

                    using (doc)
                    {
                        var root = doc.RootElement;
                        if (root.TryGetProperty("error", out var errorProp))
                        {
                            throw new TurnFailureException($"SSE server returned error: {errorProp}");
                        }

                        // Token usage arrives on a chunk of its own (empty choices) with stream_options.include_usage.
                        if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
                        {
                            usage = ParseUsage(usageProp);
                        }

                        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                        {
                            continue;
                        }

                        var choice = choices[0];
                        ChatFinishReason? chunkFinishReason = null;
                        if (choice.TryGetProperty("finish_reason", out var frProp) && frProp.ValueKind == JsonValueKind.String)
                        {
                            chunkFinishReason = ParseFinishReason(frProp.GetString());
                        }

                        if (chunkFinishReason != null)
                        {
                            terminalSignalReceived = true;
                        }

                        if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                        {
                            if (chunkFinishReason != null)
                            {
                                yield return new ChatResponseUpdate
                                {
                                    Role = ChatRole.Assistant,
                                    MessageId = attemptMessageId,
                                    ModelId = effectiveModelId,
                                    FinishReason = chunkFinishReason,
                                    AdditionalProperties = new AdditionalPropertiesDictionary
                                    {
                                        ["cn.origin"] = origin
                                    }
                                };
                            }
                            continue;
                        }

                        if (chunkFinishReason == null && delta.TryGetProperty("finish_reason", out var dfrProp) && dfrProp.ValueKind == JsonValueKind.String)
                        {
                            chunkFinishReason = ParseFinishReason(dfrProp.GetString());
                            if (chunkFinishReason != null)
                            {
                                terminalSignalReceived = true;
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
                                    toolAccumulator.AddDelta(tcElem);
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

                        if (updateContents.Count > 0 || chunkFinishReason != null)
                        {
                            yield return new ChatResponseUpdate
                            {
                                Contents = updateContents,
                                Role = ChatRole.Assistant,
                                MessageId = attemptMessageId,
                                ModelId = effectiveModelId,
                                FinishReason = chunkFinishReason,
                                AdditionalProperties = new AdditionalPropertiesDictionary
                                {
                                    ["cn.origin"] = origin
                                }
                            };
                        }
                    }
                }
            }
            finally
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }

            // A clean EOF without [DONE] or a finish_reason means the response was truncated; never commit it as success.
            if (!terminalSignalReceived)
            {
                throw new TurnFailureException("SSE stream ended without a terminal signal ([DONE] or finish_reason).");
            }

            // Emit tool calls only at the end of the stream as complete FunctionCallContent items (R3)
            if (toolAccumulator.HasCalls)
            {
                var completedCalls = toolAccumulator.GetFunctionCalls(_sessionCallIds);
                if (completedCalls.Count > 0)
                {
                    yield return new ChatResponseUpdate
                    {
                        Contents = completedCalls.Cast<AIContent>().ToList(),
                        Role = ChatRole.Assistant,
                        MessageId = attemptMessageId,
                        ModelId = effectiveModelId,
                        AdditionalProperties = new AdditionalPropertiesDictionary
                        {
                            ["cn.origin"] = origin
                        }
                    };
                }
            }

            // Token usage last, as MEAI UsageContent; nothing above this client sees the wire field names.
            if (usage != null)
            {
                yield return new ChatResponseUpdate
                {
                    Contents = [new UsageContent(usage)],
                    Role = ChatRole.Assistant,
                    MessageId = attemptMessageId,
                    ModelId = effectiveModelId,
                    AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        ["cn.origin"] = origin
                    }
                };
            }
        }
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(chatMessages, options, cancellationToken).ConfigureAwait(false))
        {
            updates.Add(update);
        }

        var allContents = new List<AIContent>();
        var reasoningBuilder = new StringBuilder();
        var textBuilder = new StringBuilder();
        var toolCalls = new List<FunctionCallContent>();

        string? messageId = null;
        string effectiveModelId = options?.ModelId ?? _modelId;
        string origin = $"{_originProvider}|{effectiveModelId}|{_protocol}";
        ChatFinishReason? finishReason = null;
        UsageDetails? usage = null;

        foreach (var update in updates)
        {
            if (update.Contents != null)
            {
                foreach (var content in update.Contents)
                {
                    if (content is UsageContent uc)
                    {
                        // Usage belongs to the response, never to the assistant message (one per stream).
                        usage = uc.Details;
                    }
                    else if (content is TextReasoningContent rc && !string.IsNullOrEmpty(rc.Text))
                    {
                        reasoningBuilder.Append(rc.Text);
                    }
                    else if (content is TextContent tc && !string.IsNullOrEmpty(tc.Text))
                    {
                        textBuilder.Append(tc.Text);
                    }
                    else if (content is FunctionCallContent fcc)
                    {
                        toolCalls.Add(fcc);
                    }
                    else if (content != null)
                    {
                        allContents.Add(content);
                    }
                }
            }
            if (update.MessageId != null) messageId = update.MessageId;
            if (update.ModelId != null) effectiveModelId = update.ModelId;
            if (update.FinishReason != null) finishReason = update.FinishReason;
        }

        if (reasoningBuilder.Length > 0)
        {
            allContents.Add(new TextReasoningContent(reasoningBuilder.ToString()));
        }
        if (textBuilder.Length > 0)
        {
            allContents.Add(new TextContent(textBuilder.ToString()));
        }
        allContents.AddRange(toolCalls);

        var assistantMessage = new ChatMessage(ChatRole.Assistant, allContents)
        {
            MessageId = messageId,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["cn.origin"] = origin
            }
        };

        var response = new ChatResponse(assistantMessage)
        {
            ModelId = effectiveModelId,
            FinishReason = finishReason,
            Usage = usage,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                ["cn.origin"] = origin
            }
        };

        return response;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceType == typeof(ChatCompletionsClient) || serviceType == typeof(IChatClient))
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
        GC.SuppressFinalize(this);
    }

    private HttpRequestMessage CreateHttpRequestMessage(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options,
        string effectiveModelId,
        bool isStreaming)
    {
        var requestUri = GetRequestUri();
        var request = new HttpRequestMessage(HttpMethod.Post, requestUri);

        // Accept header for streaming
        if (isStreaming)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        }

        // Authorization header
        string? apiKey = _profile.ApiKey ?? _profile.Provider?.ApiKey;
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        // Header extras (session-affinity, x-*, header:*)
        ApplyHeaderExtras(request);

        // Request JSON payload
        var payload = BuildRequestPayload(chatMessages, options, effectiveModelId, isStreaming);
        string jsonBody = JsonSerializer.Serialize(payload, JsonOptions);
        request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        return request;
    }

    private void ApplyHeaderExtras(HttpRequestMessage request)
    {
        if (_profile.Extras == null) return;

        foreach (var (key, value) in _profile.Extras)
        {
            if (value == null) continue;

            if (string.Equals(key, "sessionAffinity", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "session-affinity", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "session_affinity", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "x-session-affinity", StringComparison.OrdinalIgnoreCase))
            {
                string strVal = value.ToString() ?? string.Empty;
                request.Headers.TryAddWithoutValidation("session-affinity", strVal);
                request.Headers.TryAddWithoutValidation("x-session-affinity", strVal);
            }
            else if (key.StartsWith("header:", StringComparison.OrdinalIgnoreCase))
            {
                string headerName = key["header:".Length..];
                request.Headers.TryAddWithoutValidation(headerName, value.ToString());
            }
            else if (key.StartsWith("x-", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation(key, value.ToString());
            }
            else if (string.Equals(key, "headers", StringComparison.OrdinalIgnoreCase))
            {
                if (value is JsonElement je && je.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in je.EnumerateObject())
                    {
                        request.Headers.TryAddWithoutValidation(prop.Name, prop.Value.GetString() ?? prop.Value.ToString());
                    }
                }
                else if (value is IDictionary<string, object?> dict)
                {
                    foreach (var (hName, hVal) in dict)
                    {
                        if (hVal != null)
                        {
                            request.Headers.TryAddWithoutValidation(hName, hVal.ToString());
                        }
                    }
                }
            }
        }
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
        double? temp = options?.Temperature ?? _profile.Sampling?.Temperature;
        if (temp.HasValue)
        {
            payload["temperature"] = temp.Value;
        }

        double? topP = options?.TopP ?? _profile.Sampling?.TopP;
        if (topP.HasValue)
        {
            payload["top_p"] = topP.Value;
        }

        int? topK = _profile.Sampling?.TopK;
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
                if (value == null) continue;

                if (IsHeaderExtra(key) || IsClientFlagExtra(key))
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
                    if (TryConvertBool(value, out var b))
                    {
                        payload["preserve_thinking"] = b;
                    }
                }
                else if (string.Equals(key, "parallel_tool_calls", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryConvertBool(value, out var b))
                    {
                        payload["parallel_tool_calls"] = b;
                    }
                }
                else if (IsSupportedJsonType(value))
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
                string text = ExtractText(msg);
                wireMessages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "system",
                    ["content"] = text
                });
            }
            else if (msg.Role == ChatRole.User)
            {
                string text = ExtractText(msg);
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
                        string resultContent;
                        if (frc.Result is string strRes)
                        {
                            resultContent = strRes;
                        }
                        else if (frc.Result is JsonElement { ValueKind: JsonValueKind.String } strElement)
                        {
                            // A result restored from a session file comes back as a JsonElement string.
                            resultContent = strElement.GetString() ?? string.Empty;
                        }
                        else if (frc.Result != null)
                        {
                            resultContent = JsonSerializer.Serialize(frc.Result, JsonOptions);
                        }
                        else
                        {
                            resultContent = string.Empty;
                        }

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
                    string text = ExtractText(msg);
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
                bool stripReasoning = ShouldStripReasoning(msg, targetModelId);

                // Collect reasoning content
                if (!stripReasoning)
                {
                    var reasoningItems = msg.Contents.OfType<TextReasoningContent>().ToList();
                    if (reasoningItems.Count > 0)
                    {
                        string reasoningText = string.Join(string.Empty, reasoningItems.Select(r => r.Text ?? string.Empty));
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
                        string argumentsJson;
                        if (call.Arguments != null)
                        {
                            argumentsJson = JsonSerializer.Serialize(call.Arguments, JsonOptions);
                        }
                        else if (call.RawRepresentation is string rawArgs && !string.IsNullOrWhiteSpace(rawArgs))
                        {
                            argumentsJson = rawArgs;
                        }
                        else
                        {
                            argumentsJson = "{}";
                        }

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
                string text = ExtractText(msg);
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
                string text = ExtractText(msg);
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

        string? originStr = originObj is JsonElement je ? je.GetString() : originObj?.ToString();
        if (string.IsNullOrWhiteSpace(originStr))
        {
            return false;
        }

        var parts = originStr.Split('|');
        if (parts.Length >= 3)
        {
            string originModel = parts[1];
            string originProtocol = parts[2];

            // Stripped only if targeting different model/protocol origin (AD-3)
            if (!string.Equals(originModel, targetModelId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(originProtocol, _protocol, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        string currentOrigin = $"{_originProvider}|{targetModelId}|{_protocol}";
        return !string.Equals(originStr, currentOrigin, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractText(ChatMessage msg)
    {
        var textItems = msg.Contents.OfType<TextContent>().ToList();
        if (textItems.Count > 0)
        {
            return string.Join(string.Empty, textItems.Select(t => t.Text ?? string.Empty));
        }

        return msg.Text ?? string.Empty;
    }

    private Uri GetRequestUri()
    {
        string? endpoint = _profile.Provider?.Endpoint;
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            string trimmed = endpoint.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return new Uri(trimmed, UriKind.RelativeOrAbsolute);
            }
            return new Uri(trimmed + "/chat/completions", UriKind.RelativeOrAbsolute);
        }

        if (_httpClient.BaseAddress != null)
        {
            string baseUriStr = _httpClient.BaseAddress.AbsoluteUri.TrimEnd('/');
            if (baseUriStr.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return new Uri(baseUriStr, UriKind.Absolute);
            }
            return new Uri(baseUriStr + "/chat/completions", UriKind.Absolute);
        }

        return new Uri("https://api.openai.com/v1/chat/completions");
    }

    /// <summary>
    /// The origin <c>&lt;provider&gt;|&lt;model&gt;|&lt;protocol&gt;</c> a client built for <paramref name="profile"/>
    /// stamps on its assistant messages (AD-3).
    /// </summary>
    public static string OriginFor(Profile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string provider = ResolveOriginProvider(profile, ResolveProvider(profile, null));
        string modelId = profile.ModelId ?? "default";
        string protocol = string.IsNullOrWhiteSpace(profile.Protocol) ? "chat-completions" : profile.Protocol;
        return $"{provider}|{modelId}|{protocol}";
    }

    private static string ResolveOriginProvider(Profile profile, string provider)
    {
        if (provider != "custom" || string.IsNullOrWhiteSpace(profile.Provider?.Endpoint)) return provider;
        // Classification remains "custom"; reasoning provenance must distinguish its actual endpoint.
        string endpoint = profile.Provider.Endpoint.TrimEnd('/');
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            endpoint = uri.AbsoluteUri.TrimEnd('/');
        return "custom:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
    }

    private static string ResolveProvider(Profile profile, string? explicitProvider)
    {
        if (!string.IsNullOrWhiteSpace(explicitProvider))
        {
            return explicitProvider;
        }

        if (profile.Extras != null && profile.Extras.TryGetValue("provider", out var p) && p != null)
        {
            string pStr = p.ToString()!;
            if (!string.IsNullOrWhiteSpace(pStr)) return pStr;
        }

        string? endpoint = profile.Provider?.Endpoint?.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            if (endpoint.Contains("bigmodel.cn") || endpoint.Contains("zhipu")) return "zhipu";
            if (endpoint.Contains("deepseek.com")) return "deepseek";
            if (endpoint.Contains("moonshot.cn") || endpoint.Contains("kimi")) return "moonshot";
            if (endpoint.Contains("dashscope.aliyuncs.com") || endpoint.Contains("aliyun")) return "dashscope";
            if (endpoint.Contains("fireworks.ai")) return "fireworks";
            if (endpoint.Contains("openrouter.ai")) return "openrouter";
            if (endpoint.Contains("openai.com")) return "openai";
        }

        return "custom";
    }

    private static bool IsTransientStatusCode(HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        return code == 429 || (code >= 500 && code <= 504);
    }

    private TimeSpan GetBackoff(int attempt, RetryConditionHeaderValue? retryAfter = null)
    {
        if (retryAfter != null)
        {
            if (retryAfter.Delta.HasValue)
            {
                return retryAfter.Delta.Value;
            }
            if (retryAfter.Date.HasValue)
            {
                var delay = retryAfter.Date.Value - DateTimeOffset.UtcNow;
                return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
            }
        }

        if (_initialBackoff == TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        double factor = Math.Pow(2, attempt - 1);
        return TimeSpan.FromMilliseconds(_initialBackoff.TotalMilliseconds * factor);
    }

    private static ChatFinishReason? ParseFinishReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return null;
        return reason.ToLowerInvariant() switch
        {
            "stop" => ChatFinishReason.Stop,
            "length" => ChatFinishReason.Length,
            "tool_calls" or "function_call" => ChatFinishReason.ToolCalls,
            "content_filter" => ChatFinishReason.ContentFilter,
            _ => new ChatFinishReason(reason)
        };
    }

    private static bool IsHeaderExtra(string key)
    {
        return string.Equals(key, "sessionAffinity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "session-affinity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "session_affinity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "x-session-affinity", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("x-", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("header:", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "headers", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Extras the client interprets as its own flags; they are never forwarded into the request body.</summary>
    private static bool IsClientFlagExtra(string key) =>
        string.Equals(key, StreamUsageExtra, StringComparison.OrdinalIgnoreCase);

    /// <summary>Profile extras flag: <c>false</c> stops the client from sending <c>stream_options.include_usage</c>.</summary>
    public const string StreamUsageExtra = "streamUsage";

    private bool IsStreamUsageDisabled()
    {
        if (_profile.Extras == null) return false;
        foreach (var (key, value) in _profile.Extras)
        {
            if (string.Equals(key, StreamUsageExtra, StringComparison.OrdinalIgnoreCase) &&
                value != null && TryConvertBool(value, out bool enabled) && !enabled)
            {
                return true;
            }
        }

        return false;
    }

    private static UsageDetails ParseUsage(JsonElement usage)
    {
        static long? Count(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object &&
            parent.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt64(out long value)
                ? value
                : null;

        long? cached = usage.TryGetProperty("prompt_tokens_details", out var promptDetails)
            ? Count(promptDetails, "cached_tokens")
            : null;
        long? reasoning = usage.TryGetProperty("completion_tokens_details", out var completionDetails)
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
    /// Disposes a non-success response and throws <see cref="HttpRequestException"/> carrying the status code and the
    /// first 1000 characters of the body, so provider rejections (e.g. an unsupported request parameter) are diagnosable.
    /// </summary>
    private static async Task ThrowForStatusAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using (response)
        {
            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                body = string.Empty;
            }

            if (body.Length > MaxErrorBodyChars)
            {
                body = body[..MaxErrorBodyChars];
            }

            int code = (int)response.StatusCode;
            string message = $"Provider returned HTTP {code} ({response.ReasonPhrase ?? response.StatusCode.ToString()})";
            if (!string.IsNullOrWhiteSpace(body))
            {
                message += ": " + body.Trim();
            }

            throw new HttpRequestException(message, null, response.StatusCode);
        }
    }

    private const int MaxErrorBodyChars = 1000;

    private static bool TryConvertBool(object value, out bool result)
    {
        if (value is bool b) { result = b; return true; }
        if (value is JsonElement je && (je.ValueKind == JsonValueKind.True || je.ValueKind == JsonValueKind.False))
        {
            result = je.GetBoolean();
            return true;
        }
        if (bool.TryParse(value?.ToString(), out result)) return true;
        result = false;
        return false;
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
            if (je.TryGetInt64(out long l)) { result = l; return true; }
            if (je.TryGetDouble(out double d)) { result = d; return true; }
        }
        if (int.TryParse(value?.ToString(), out int i)) { result = i; return true; }
        if (double.TryParse(value?.ToString(), out double dbl)) { result = dbl; return true; }
        result = 0;
        return false;
    }

    private static bool IsSupportedJsonType(object value)
    {
        return value is string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
            or JsonElement or IDictionary<string, object?> or IList<object?> or Array;
    }
}
