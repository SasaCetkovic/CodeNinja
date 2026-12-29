using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

internal readonly record struct StreamStep(List<AIContent>? Contents, ChatFinishReason? FinishReason = null, bool Stop = false)
{
    public static StreamStep None => default;

    public static StreamStep Of(AIContent? content)
    {
        return content is null ? default : new StreamStep([content]);
    }
}

internal abstract class ProtocolStreamState(string? secret)
{
    public ToolCallAccumulator Calls { get; } = new();

    public RequestRecovery? Recovery { get; set; }
    protected bool BeforeOutput { get; set; } = true;

    protected bool HasGeneratedTokens => Usage is { OutputTokenCount: > 0 } or { ReasoningTokenCount: > 0 };

    // Tool calls, signed reasoning, refusals and generated tokens may not yield live updates.
    protected TurnFailureException? Rejection(JsonElement root, string prefix)
    {
        if (Recovery?.FromError(root) is not { } rejection)
        {
            return null;
        }
        var message = $"{prefix}: {rejection.Message}";
        return BeforeOutput && !Calls.HasCalls && !HasGeneratedTokens
            ? new TurnFailureException(message, rejection)
            : new TurnFailureException(message);
    }

    public virtual UsageDetails? Usage { get; protected set; }

    // MEAI has no fields for these. Keep them out of messages and read them from this request's state.
    public long? CacheWriteTokens { get; private set; }
    public decimal? ReportedCostUsd { get; private set; }

    protected void ReadBilling(JsonElement usage, JsonElement inputDetails = default)
    {
        CacheWriteTokens = Number(usage, "cache_creation_input_tokens") ?? Number(usage, "cache_write_tokens")
            ?? (inputDetails.ValueKind == JsonValueKind.Object ? Number(inputDetails, "cache_write_tokens") : null)
            ?? CacheWriteTokens;

        // Unqualified 'cost' can be in credits or another currency. Only accept explicitly USD amounts.
        if (usage.TryGetProperty("cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number &&
            cost.TryGetDecimal(out var dollars) && dollars >= 0)
        {
            ReportedCostUsd = dollars;
        }
    }

    // EOF alone cannot distinguish a complete response from a dropped connection.
    public bool Terminal { get; protected set; }

    public abstract string UnterminatedMessage { get; }

    public virtual string? ProtectedReasoning => null;

    public abstract StreamStep Handle(SseEvent item);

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

    // Redact before truncating so a partial credential cannot slip through.
    protected string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = ProtocolClientSupport.Redact(text.Trim(), secret);

        return text.Length > ProtocolClientSupport.MaxErrorBodyChars ? text[..ProtocolClientSupport.MaxErrorBodyChars] : text;
    }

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

    protected static TextContent? TextOf(string? text)
    {
        return string.IsNullOrEmpty(text) ? null : new TextContent(text);
    }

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
