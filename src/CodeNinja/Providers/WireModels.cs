using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Providers;

// ---- Chat Completions wire models ----

internal sealed class ChatCompletionsRequest
{
    [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    [JsonPropertyName("messages"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ChatCompletionsMessage>? Messages { get; set; }

    [JsonPropertyName("stream"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Stream { get; set; }

    [JsonPropertyName("stream_options"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatCompletionsStreamOptions? StreamOptions { get; set; }

    [JsonPropertyName("temperature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Temperature { get; set; }

    [JsonPropertyName("top_p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TopP { get; set; }

    [JsonPropertyName("top_k"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? TopK { get; set; }

    [JsonPropertyName("max_tokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTokens { get; set; }

    [JsonPropertyName("stop"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IList<string>? Stop { get; set; }

    [JsonPropertyName("reasoning_effort"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningEffort { get; set; }

    [JsonPropertyName("preserve_thinking"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PreserveThinking { get; set; }

    [JsonPropertyName("parallel_tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ParallelToolCalls { get; set; }

    [JsonPropertyName("tools"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ChatCompletionsTool>? Tools { get; set; }

    [JsonPropertyName("tool_choice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ChatCompletionsToolChoice? ToolChoice { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extras { get; set; }

    /// <summary>Clears any declared property with the same JSON name as <paramref name="key" /> so <see cref="Extras" /> overrides it cleanly.</summary>
    public void ClearDeclaredProperty(string key)
    {
        switch (key)
        {
            case "model": Model = null; break;
            case "messages": Messages = null; break;
            case "stream": Stream = null; break;
            case "stream_options": StreamOptions = null; break;
            case "temperature": Temperature = null; break;
            case "top_p": TopP = null; break;
            case "top_k": TopK = null; break;
            case "max_tokens": MaxTokens = null; break;
            case "stop": Stop = null; break;
            case "reasoning_effort": ReasoningEffort = null; break;
            case "preserve_thinking": PreserveThinking = null; break;
            case "parallel_tool_calls": ParallelToolCalls = null; break;
            case "tools": Tools = null; break;
            case "tool_choice": ToolChoice = null; break;
        }
    }
}

internal sealed record ChatCompletionsStreamOptions(
    [property: JsonPropertyName("include_usage")] bool IncludeUsage);

internal sealed record ChatCompletionsTool(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] ChatCompletionsFunctionDef Function);

internal sealed record ChatCompletionsFunctionDef(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("parameters")] JsonElement Parameters);

internal sealed record ChatCompletionsNamedFunction(
    [property: JsonPropertyName("name")] string Name);

internal sealed record ChatCompletionsNamedToolChoice(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] ChatCompletionsNamedFunction Function);

/// <summary>Chat Completions <c>tool_choice</c>: <c>"auto"</c>, <c>"none"</c>, <c>"required"</c> or a named function object.</summary>
internal union ChatCompletionsToolChoice(string, ChatCompletionsNamedToolChoice);

[JsonPolymorphic]
[JsonDerivedType(typeof(ChatCompletionsTextMessage))]
[JsonDerivedType(typeof(ChatCompletionsToolMessage))]
[JsonDerivedType(typeof(ChatCompletionsAssistantMessage))]
internal closed record ChatCompletionsMessage;

internal sealed record ChatCompletionsTextMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content) : ChatCompletionsMessage;

internal sealed record ChatCompletionsToolMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("tool_call_id")] string ToolCallId,
    [property: JsonPropertyName("content")] string Content) : ChatCompletionsMessage;

internal sealed record ChatCompletionsAssistantMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("reasoning_content"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningContent,
    [property: JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<ChatCompletionsToolCall>? ToolCalls,
    [property: JsonPropertyName("content")] string? Content) : ChatCompletionsMessage;

internal sealed record ChatCompletionsToolCall(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("function")] ChatCompletionsToolCallFunction Function);

internal sealed record ChatCompletionsToolCallFunction(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments);

// ---- Anthropic Messages wire models ----

internal sealed class AnthropicRequest
{
    [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    [JsonPropertyName("max_tokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTokens { get; set; }

    [JsonPropertyName("stream"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Stream { get; set; }

    [JsonPropertyName("cache_control"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnthropicCacheControl? CacheControl { get; set; }

    [JsonPropertyName("system"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? System { get; set; }

    [JsonPropertyName("messages"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AnthropicMessage>? Messages { get; set; }

    [JsonPropertyName("tools"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AnthropicTool>? Tools { get; set; }

    [JsonPropertyName("tool_choice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnthropicToolChoice? ToolChoice { get; set; }

    [JsonPropertyName("thinking"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnthropicThinking? Thinking { get; set; }

    [JsonPropertyName("output_config"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnthropicOutputConfig? OutputConfig { get; set; }

    [JsonPropertyName("temperature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Temperature { get; set; }

    [JsonPropertyName("top_p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TopP { get; set; }

    [JsonPropertyName("top_k"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TopK { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extras { get; set; }

    /// <summary>Clears any declared property with the same JSON name as <paramref name="key" /> so <see cref="Extras" /> replaces it cleanly.</summary>
    public void ClearDeclaredProperty(string key)
    {
        switch (key)
        {
            case "model": Model = null; break;
            case "max_tokens": MaxTokens = null; break;
            case "stream": Stream = null; break;
            case "cache_control": CacheControl = null; break;
            case "system": System = null; break;
            case "messages": Messages = null; break;
            case "tools": Tools = null; break;
            case "tool_choice": ToolChoice = null; break;
            case "thinking": Thinking = null; break;
            case "output_config": OutputConfig = null; break;
            case "temperature": Temperature = null; break;
            case "top_p": TopP = null; break;
            case "top_k": TopK = null; break;
        }
    }
}

internal sealed record AnthropicCacheControl(
    [property: JsonPropertyName("type")] string Type);

internal sealed record AnthropicThinking(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("display")] string Display);

internal sealed record AnthropicOutputConfig(
    [property: JsonPropertyName("effort")] string Effort);

internal sealed record AnthropicTool(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("input_schema")] JsonElement InputSchema);

internal sealed record AnthropicToolChoice(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null);

internal sealed record AnthropicMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] List<AnthropicContentBlock> Content);

[JsonPolymorphic]
[JsonDerivedType(typeof(AnthropicTextBlock))]
[JsonDerivedType(typeof(AnthropicToolUseBlock))]
[JsonDerivedType(typeof(AnthropicToolResultBlock))]
[JsonDerivedType(typeof(AnthropicRawBlock))]
internal closed record AnthropicContentBlock;

internal sealed record AnthropicTextBlock(
    [property: JsonPropertyName("text")] string Text) : AnthropicContentBlock
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public string Type => "text";
}

internal sealed record AnthropicToolUseBlock(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("input")] JsonElement Input) : AnthropicContentBlock
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public string Type => "tool_use";
}

internal sealed record AnthropicToolResultBlock(
    [property: JsonPropertyName("tool_use_id")] string ToolUseId,
    [property: JsonPropertyName("content")] string Content) : AnthropicContentBlock
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public string Type => "tool_result";
}

/// <summary>An opaque wire block (such as Anthropic <c>thinking</c> or <c>redacted_thinking</c>), kept field for field.</summary>
internal sealed record AnthropicRawBlock : AnthropicContentBlock
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Fields { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>One entry in <see cref="Microsoft.Extensions.AI.TextReasoningContent.ProtectedData" /> for Anthropic replay.</summary>
[JsonPolymorphic]
[JsonDerivedType(typeof(AnthropicTextStub))]
[JsonDerivedType(typeof(AnthropicToolUseStub))]
[JsonDerivedType(typeof(AnthropicRawRecordedBlock))]
internal closed record AnthropicRecordedEntry;

internal sealed record AnthropicTextStub(
    [property: JsonPropertyName("length")] int Length) : AnthropicRecordedEntry
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public string Type => "text";
}

internal sealed record AnthropicToolUseStub : AnthropicRecordedEntry
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public string Type => "tool_use";
}

internal sealed record AnthropicRawRecordedBlock : AnthropicRecordedEntry
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Fields { get; set; } = new(StringComparer.Ordinal);
}

// ---- Responses wire models ----

internal sealed class ResponsesRequest
{
    [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }

    [JsonPropertyName("stream"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Stream { get; set; }

    [JsonPropertyName("instructions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Instructions { get; set; }

    [JsonPropertyName("input"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ResponsesInputItem>? Input { get; set; }

    [JsonPropertyName("tools"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ResponsesTool>? Tools { get; set; }

    [JsonPropertyName("tool_choice"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResponsesToolChoice? ToolChoice { get; set; }

    [JsonPropertyName("parallel_tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ParallelToolCalls { get; set; }

    [JsonPropertyName("reasoning"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResponsesReasoning? Reasoning { get; set; }

    [JsonPropertyName("store"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Store { get; set; }

    [JsonPropertyName("include"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Include { get; set; }

    [JsonPropertyName("prompt_cache_key"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PromptCacheKey { get; set; }

    [JsonPropertyName("temperature"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Temperature { get; set; }

    [JsonPropertyName("top_p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TopP { get; set; }

    [JsonPropertyName("max_output_tokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxOutputTokens { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extras { get; set; }

    /// <summary>Clears any declared property with the same JSON name as <paramref name="key" /> so <see cref="Extras" /> replaces it cleanly.</summary>
    public void ClearDeclaredProperty(string key)
    {
        switch (key)
        {
            case "model": Model = null; break;
            case "stream": Stream = null; break;
            case "instructions": Instructions = null; break;
            case "input": Input = null; break;
            case "tools": Tools = null; break;
            case "tool_choice": ToolChoice = null; break;
            case "parallel_tool_calls": ParallelToolCalls = null; break;
            case "reasoning": Reasoning = null; break;
            case "store": Store = null; break;
            case "include": Include = null; break;
            case "prompt_cache_key": PromptCacheKey = null; break;
            case "temperature": Temperature = null; break;
            case "top_p": TopP = null; break;
            case "max_output_tokens": MaxOutputTokens = null; break;
        }
    }
}

internal sealed record ResponsesReasoning(
    [property: JsonPropertyName("effort"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Effort,
    [property: JsonPropertyName("summary")] string Summary);

internal sealed record ResponsesTool(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("strict")] bool Strict,
    [property: JsonPropertyName("parameters")] JsonElement Parameters);

internal sealed record ResponsesNamedToolChoice(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("name")] string Name);

/// <summary>Responses <c>tool_choice</c>: <c>"auto"</c>, <c>"none"</c>, <c>"required"</c> or a named function object.</summary>
internal union ResponsesToolChoice(string, ResponsesNamedToolChoice);

[JsonPolymorphic]
[JsonDerivedType(typeof(ResponsesMessageItem))]
[JsonDerivedType(typeof(ResponsesFunctionCallItem))]
[JsonDerivedType(typeof(ResponsesFunctionCallOutputItem))]
[JsonDerivedType(typeof(ResponsesRawItem))]
internal closed record ResponsesInputItem;

internal sealed record ResponsesTextContent(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string Text);

internal sealed record ResponsesMessageItem(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] ResponsesTextContent[] Content) : ResponsesInputItem
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public string Type => "message";
}

internal sealed record ResponsesFunctionCallItem(
    [property: JsonPropertyName("call_id")] string CallId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("arguments")] string Arguments) : ResponsesInputItem
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public string Type => "function_call";
}

internal sealed record ResponsesFunctionCallOutputItem(
    [property: JsonPropertyName("call_id")] string CallId,
    [property: JsonPropertyName("output")] string Output) : ResponsesInputItem
{
    [JsonPropertyName("type"), JsonPropertyOrder(-1)]
    public string Type => "function_call_output";
}

/// <summary>An opaque Responses item (such as encrypted <c>reasoning</c>), kept field for field.</summary>
internal sealed record ResponsesRawItem : ResponsesInputItem
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Fields { get; set; } = new(StringComparer.Ordinal);
}
