using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Session;

/// <summary>One canonical tool entry hashed in <see cref="PrefixHashes" />.</summary>
internal sealed record CanonicalToolEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("schema")] JsonElement? Schema);

/// <summary>One JSONL line in <c>&lt;sessionId&gt;.chat.jsonl</c>, discriminated by <c>t</c>.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t")]
[JsonDerivedType(typeof(SessionChatHeaderLine), "header")]
[JsonDerivedType(typeof(SessionChatMsgLine), "msg")]
[JsonDerivedType(typeof(SessionChatQuestionLine), "question")]
[JsonDerivedType(typeof(SessionChatResolutionLine), "resolution")]
[JsonDerivedType(typeof(SessionChatCursorLine), "cursor")]
internal closed record SessionChatLine(
    [property: JsonPropertyName("ts"), JsonPropertyOrder(-1)] string Ts);

internal sealed record SessionChatHeaderLine(
    string Ts,
    [property: JsonPropertyName("schema")] string Schema,
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("sessionId")] string SessionId) : SessionChatLine(Ts);

internal sealed record SessionChatMsgLine(
    string Ts,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("mentions")] IReadOnlyList<string> Mentions) : SessionChatLine(Ts);

internal sealed record SessionChatQuestionLine(
    string Ts,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("text")] string Text) : SessionChatLine(Ts);

internal sealed record SessionChatResolutionLine(
    string Ts,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("text")] string? Text) : SessionChatLine(Ts);

internal sealed record SessionChatCursorLine(
    string Ts,
    [property: JsonPropertyName("agent")] string Agent,
    [property: JsonPropertyName("id")] long Id) : SessionChatLine(Ts);

internal sealed record SessionChatRenderedMessage(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("ts")] string Ts,
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("mentions")] IReadOnlyList<string> Mentions,
    [property: JsonPropertyName("text")] string Text);

internal sealed record SessionChatRenderedResolution(
    [property: JsonPropertyName("ts")] string Ts,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("answer")] string? Answer);

internal sealed record SessionChatRenderedQuestion(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("ts")] string Ts,
    [property: JsonPropertyName("sender")] string Sender,
    [property: JsonPropertyName("question")] string Question,
    [property: JsonPropertyName("resolution")] SessionChatRenderedResolution? Resolution);

/// <summary>Source-generated serialization metadata for Session models.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PrefixHashes))]
[JsonSerializable(typeof(List<CanonicalToolEntry>))]
[JsonSerializable(typeof(SessionChatLine))]
[JsonSerializable(typeof(SessionChatRenderedMessage))]
[JsonSerializable(typeof(SessionChatRenderedQuestion))]
internal sealed partial class SessionJsonContext : JsonSerializerContext
{
    /// <summary>Relaxed escaping for <see cref="SessionChat" /> JSONL lines and rendered messages.</summary>
    public static SessionJsonContext Relaxed { get; } = new(JsonText.CreateRelaxedOptions());
}
