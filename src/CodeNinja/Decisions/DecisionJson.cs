using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Decisions;

// Match the wire encoding so the byte budget counts non-ASCII text at its UTF-8 size.
internal static class DecisionJson
{
    internal static readonly JsonSerializerOptions Options = JsonText.Relaxed;

    private static readonly JsonWriterOptions _writerOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonWriterOptions _deepWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 1024
    };

    internal static int QuestionMemberBytes(DecisionQuestion question)
    {
        var counter = new ByteCountWriter();
        using (var writer = new Utf8JsonWriter(counter, _writerOptions))
        {
            JsonSerializer.Serialize(writer, question.ToWire(), DecisionsJsonContext.Wire.DecisionQuestionWire);
        }

        // The serialized question excludes the colon after the ID.
        return Encoding.UTF8.GetByteCount(JsonText.Quote(question.Id)) + 1 + counter.ByteCount;
    }

    internal static int Utf8ByteCount(JsonObject obj)
    {
        var counter = new ByteCountWriter();
        using (var writer = new Utf8JsonWriter(counter, _writerOptions))
        {
            obj.WriteTo(writer, Options);
        }

        return counter.ByteCount;
    }

    // The text fallback still has to serialize states too deep for a structured request.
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
