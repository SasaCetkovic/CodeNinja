using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Decisions;

/// <summary>
///     The one JSON form of decision requests, shared by the state filters, <see cref="DecisionLimits" /> (byte budget) and
///     the engines. Relaxed escaping keeps non-ASCII text at its UTF-8 size.
/// </summary>
internal static class DecisionJson
{
    internal static readonly JsonSerializerOptions Options = JsonText.Relaxed;

    private static readonly JsonWriterOptions _writerOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonWriterOptions _deepWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 1024
    };

    /// <summary>UTF-8 byte length of <paramref name="question" />'s serialized <c>"id":{...}</c> member.</summary>
    internal static int QuestionMemberBytes(DecisionQuestion question)
    {
        var counter = new ByteCountWriter();
        using (var writer = new Utf8JsonWriter(counter, _writerOptions))
        {
            JsonSerializer.Serialize(writer, question.ToWire(), DecisionsJsonContext.Wire.DecisionQuestionWire);
        }

        // Quoted id + ':' + question object bytes.
        return Encoding.UTF8.GetByteCount(JsonText.Quote(question.Id)) + 1 + counter.ByteCount;
    }

    /// <summary>UTF-8 byte length of <paramref name="obj" /> serialized with <see cref="Options" />.</summary>
    internal static int Utf8ByteCount(JsonObject obj)
    {
        var counter = new ByteCountWriter();
        using (var writer = new Utf8JsonWriter(counter, _writerOptions))
        {
            obj.WriteTo(writer, Options);
        }

        return counter.ByteCount;
    }

    /// <summary>
    ///     Serializes <paramref name="obj" /> as compact relaxed JSON, allowing nesting deeper than
    ///     <see cref="Utf8JsonWriter" />'s default depth limit of 64 so over-deep structured states convert cleanly to text.
    /// </summary>
    internal static string SerializeObject(JsonObject obj)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, _deepWriterOptions))
        {
            obj.WriteTo(writer, Options);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
