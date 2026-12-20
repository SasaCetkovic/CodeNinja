using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Tests.Cli;

/// <summary>
///     Shared Chat Completions SSE chunk builders for CLI/REPL tests, replacing copy-pasted anonymous-object
///     <c>JsonSerializer.Serialize(..., TestJson.Options)</c> helpers across test files.
/// </summary>
internal static class FakeChatSse
{
    public static string Text(string content) =>
        JsonSerializer.Serialize(new SseChunk([new SseChoice(new SseDelta(Content: content))]), TestSseJsonContext.Default.SseChunk);

    public static string Reasoning(string reasoning) =>
        JsonSerializer.Serialize(new SseChunk([new SseChoice(new SseDelta(ReasoningContent: reasoning))]), TestSseJsonContext.Default.SseChunk);

    public static string ToolCall(
        string name,
        object arguments,
        string id = "call",
        string? finishReason = null,
        string? content = null,
        string? reasoning = null)
    {
        var call = new SseToolCall(0, id, "function", new SseToolFunction(name, ArgsJson(arguments)));
        return JsonSerializer.Serialize(
            new SseChunk([new SseChoice(new SseDelta(content, reasoning, [call]), finishReason)]),
            TestSseJsonContext.Default.SseChunk);
    }

    public static string ToolCalls(
        IReadOnlyList<(string Name, object Arguments, string Id)> calls,
        string? finishReason = null,
        string? content = null,
        string? reasoning = null)
    {
        var items = calls.Select((call, index) =>
            new SseToolCall(index, call.Id, "function", new SseToolFunction(call.Name, ArgsJson(call.Arguments)))).ToArray();
        return JsonSerializer.Serialize(
            new SseChunk([new SseChoice(new SseDelta(content, reasoning, items), finishReason)]),
            TestSseJsonContext.Default.SseChunk);
    }

    public static string ToolCalls(params (string Name, object Arguments, string Id)[] calls) =>
        ToolCalls((IReadOnlyList<(string Name, object Arguments, string Id)>)calls);

    private static string ArgsJson(object arguments) =>
        arguments is string raw ? raw : TestJson.Serialize(arguments);

    internal sealed record SseChunk(
        [property: JsonPropertyName("choices")] SseChoice[] Choices);

    internal sealed record SseChoice(
        [property: JsonPropertyName("delta")] SseDelta Delta,
        [property: JsonPropertyName("finish_reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FinishReason = null);

    internal sealed record SseDelta(
        [property: JsonPropertyName("content"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Content = null,
        [property: JsonPropertyName("reasoning_content"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningContent = null,
        [property: JsonPropertyName("tool_calls"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SseToolCall[]? ToolCalls = null);

    internal sealed record SseToolCall(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("function")] SseToolFunction Function);

    internal sealed record SseToolFunction(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("arguments")] string Arguments);
}

[JsonSerializable(typeof(FakeChatSse.SseChunk))]
internal sealed partial class TestSseJsonContext : JsonSerializerContext;
