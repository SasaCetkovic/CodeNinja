using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Decisions;

/// <summary>
///     The state carried by a <see cref="DecisionRequest" />: either a structured JSON object (produced from a decision
///     point's typed state record and sent straight to the engine without string round-tripping when within
///     <see cref="DecisionLimits.MaxStateDepth" /> and the byte budget) or explicit plain/truncated text. The union
///     distinction is intentional: an explicit <see cref="string" /> state always stays text on the wire and is never
///     re-parsed into an object, even when its text happens to look like JSON.
/// </summary>
public union DecisionState(JsonObject, string)
{
    /// <summary>Creates a structured state from a typed record via its compile-time <see cref="JsonTypeInfo{T}" />.</summary>
    public static DecisionState FromObject<T>(T state, JsonTypeInfo<T> typeInfo)
    {
        var node = JsonSerializer.SerializeToNode(state, typeInfo) as JsonObject
                   ?? throw new InvalidOperationException($"State type '{typeof(T)}' must serialize as a JSON object.");

        return new DecisionState(node);
    }

    /// <summary>The state as its relaxed-JSON wire text (or raw string for a text state).</summary>
    public string ToWireText()
    {
        return Value switch
        {
            JsonObject obj => DecisionJson.SerializeObject(obj),
            string text => text,
            _ => string.Empty
        };
    }

    /// <summary>The UTF-8 byte length of <see cref="ToWireText" />.</summary>
    public int Utf8ByteCount()
    {
        return Value switch
        {
            JsonObject obj => DecisionJson.Utf8ByteCount(obj),
            string text => Encoding.UTF8.GetByteCount(text),
            _ => 0
        };
    }

    /// <summary>True when this state is a structured JSON object rather than plain/truncated text.</summary>
    public bool IsObject => Value is JsonObject;
}

/// <summary>Wire DTO for a <see cref="DecisionQuestion" />, serialized by <see cref="DecisionsJsonContext" /> and <c>JevJsonContext</c>.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(NoulQuestionWire), "noul")]
[JsonDerivedType(typeof(ChoiceQuestionWire), "choice")]
[JsonDerivedType(typeof(ScoreQuestionWire), "score")]
public closed record DecisionQuestionWire(
    [property: JsonPropertyName("instructions"), JsonPropertyOrder(-1)] string Instructions);

public sealed record NoulCriteriaWire(
    [property: JsonPropertyName("true"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? True,
    [property: JsonPropertyName("false"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? False);

public sealed record NoulQuestionWire(
    string Instructions,
    [property: JsonPropertyName("criteria"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NoulCriteriaWire? Criteria)
    : DecisionQuestionWire(Instructions);

public sealed record ChoiceQuestionWire(
    string Instructions,
    [property: JsonPropertyName("criteria")] IReadOnlyDictionary<string, string?> Criteria)
    : DecisionQuestionWire(Instructions);

public sealed record ScoreQuestionWire(
    string Instructions,
    [property: JsonPropertyName("criteria")] IReadOnlyList<string> Criteria)
    : DecisionQuestionWire(Instructions);

/// <summary>Source-generated serialization metadata for Decisions: wire questions and the <c>jev</c> diagnostics entry.</summary>
[JsonSerializable(typeof(DecisionQuestionWire))]
[JsonSerializable(typeof(DecisionLogEntry))]
internal sealed partial class DecisionsJsonContext : JsonSerializerContext
{
    /// <summary>Relaxed-escaping options for decision wire questions.</summary>
    public static DecisionsJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());

    /// <summary>CamelCase diagnostics options for <see cref="DecisionLogEntry" />.</summary>
    public static DecisionsJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}

/// <summary>An <see cref="IBufferWriter{T}" /> that counts written UTF-8 bytes without allocating the output buffer.</summary>
internal sealed class ByteCountWriter : IBufferWriter<byte>
{
    private byte[] _scratch = new byte[4096];

    public int ByteCount { get; private set; }

    public void Advance(int count)
    {
        ByteCount += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _scratch;
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _scratch;
    }

    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint > _scratch.Length)
        {
            _scratch = new byte[sizeHint];
        }
    }
}
