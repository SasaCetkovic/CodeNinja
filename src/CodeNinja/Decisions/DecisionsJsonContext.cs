using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Decisions;

// A string must stay text on the wire, even if it happens to contain valid JSON.
public union DecisionState(JsonObject, string)
{
    public static DecisionState FromObject<T>(T state, JsonTypeInfo<T> typeInfo)
    {
        var node = JsonSerializer.SerializeToNode(state, typeInfo) as JsonObject
                   ?? throw new InvalidOperationException($"State type '{typeof(T)}' must serialize as a JSON object.");

        return new DecisionState(node);
    }

    public string ToWireText()
    {
        return Value switch
        {
            JsonObject obj => DecisionJson.SerializeObject(obj),
            string text => text,
            _ => string.Empty
        };
    }

    public int Utf8ByteCount()
    {
        return Value switch
        {
            JsonObject obj => DecisionJson.Utf8ByteCount(obj),
            string text => Encoding.UTF8.GetByteCount(text),
            _ => 0
        };
    }

    public bool IsObject => Value is JsonObject;
}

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

[JsonSerializable(typeof(DecisionQuestionWire))]
[JsonSerializable(typeof(DecisionLogEntry))]
internal sealed partial class DecisionsJsonContext : JsonSerializerContext
{
    public static DecisionsJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());

    public static DecisionsJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}

// Checking the byte budget shouldn't require a buffer the size of the whole request.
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
