using System.Text.Json;
using CodeNinja.Exceptions;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     What one SSE event gives the stream driver: contents to stream (none for null or empty), a finish reason, and
///     whether the read stops after it. An update is yielded when there are contents or a finish reason.
/// </summary>
internal readonly record struct StreamStep(List<AIContent>? Contents, ChatFinishReason? FinishReason = null, bool Stop = false)
{
    public static StreamStep None => default;

    public static StreamStep Of(AIContent? content)
    {
        return content is null ? default : new StreamStep([content]);
    }
}

/// <summary>
///     What one protocol client's stream has produced so far: <see cref="Handle" /> reads each SSE event, and the
///     shared driver (<see cref="ProtocolChatClient" />) streams the steps, then the protected reasoning, the complete tool
///     calls and the usage. Holds the helpers every protocol's event reader shares.
/// </summary>
/// <param name="secret">The credential the request was signed with; <see cref="Clean" /> cuts it out of server text.</param>
internal abstract class ProtocolStreamState(string? secret)
{
    public ToolCallAccumulator Calls { get; } = new();

    public virtual UsageDetails? Usage { get; protected set; }

    /// <summary>Whether the stream reached its protocol's terminal signal.</summary>
    public bool Terminal { get; protected set; }

    /// <summary>The <see cref="TurnFailureException" /> message of a stream that ends without its terminal signal.</summary>
    public abstract string UnterminatedMessage { get; }

    /// <summary>The opaque reasoning the stream carried, as one <see cref="TextReasoningContent.ProtectedData" />; null for none.</summary>
    public virtual string? ProtectedReasoning => null;

    /// <exception cref="TurnFailureException">The event fails the turn.</exception>
    public abstract StreamStep Handle(SseEvent item);

    /// <summary>The event's JSON, or the <see cref="TurnFailureException" /> malformed data is.</summary>
    protected static JsonDocument JsonOf(SseEvent item)
    {
        try
        {
            return item.Json();
        }
        catch (JsonException ex)
        {
            throw new TurnFailureException($"SSE stream carried a malformed JSON chunk: {ex.Message}", ex);
        }
    }

    /// <summary>Server-provided text for an exception message: no credential, and at most 1000 characters.</summary>
    protected string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = ProtocolClientSupport.Redact(text.Trim(), secret);

        return text.Length > ProtocolClientSupport.MaxErrorBodyChars ? text[..ProtocolClientSupport.MaxErrorBodyChars] : text;
    }

    /// <summary><c>&lt;kind&gt;: &lt;message&gt;</c>, with whichever of the two the error names.</summary>
    protected static string Describe(string? kind, string? message)
    {
        return (kind, message) switch
        {
            (not null, not null) => $"{kind}: {message}",
            (not null, null) => kind,
            (null, not null) => message,
            _ => "no error details"
        };
    }

    /// <summary>A text update for <paramref name="text" />; null for null or empty text.</summary>
    protected static TextContent? TextOf(string? text)
    {
        return string.IsNullOrEmpty(text) ? null : new TextContent(text);
    }

    /// <summary>A reasoning update for <paramref name="text" />; null for null or empty text.</summary>
    protected static TextReasoningContent? ReasoningOf(string? text)
    {
        return string.IsNullOrEmpty(text) ? null : new TextReasoningContent(text);
    }

    protected static string? Text(JsonElement parent, string name)
    {
        return parent.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    protected static long? Number(JsonElement parent, string name)
    {
        return parent.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var value)
            ? value
            : null;
    }
}
