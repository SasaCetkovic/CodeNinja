using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Utilities;

public static class JsonValues
{
    public static JsonElement Null { get; } = JsonElement.Parse("null"u8);

    public static JsonElement True { get; } = JsonElement.Parse("true"u8);

    public static JsonElement False { get; } = JsonElement.Parse("false"u8);

    public static JsonElement EmptyObject { get; } = JsonElement.Parse("{}"u8);

    public static JsonElement FromString(string? value)
    {
        return value is null ? Null : JsonSerializer.SerializeToElement(value, CommonJsonContext.Default.String);
    }

    public static JsonElement FromBool(bool value)
    {
        return value ? True : False;
    }

    public static JsonElement FromNumber(int value)
    {
        return JsonSerializer.SerializeToElement(value, CommonJsonContext.Default.Int32);
    }

    public static JsonElement FromNumber(long value)
    {
        return JsonSerializer.SerializeToElement(value, CommonJsonContext.Default.Int64);
    }

    public static JsonElement FromNumber(double value)
    {
        return JsonSerializer.SerializeToElement(value, CommonJsonContext.Default.Double);
    }

    public static JsonElement FromStrings(IReadOnlyList<string> values)
    {
        return JsonSerializer.SerializeToElement(values, CommonJsonContext.Default.IReadOnlyListString);
    }

    public static JsonElement FromObject(IReadOnlyDictionary<string, JsonElement> entries)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in entries)
            {
                writer.WritePropertyName(key);
                if (value.ValueKind == JsonValueKind.Undefined)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return JsonElement.Parse(buffer.WrittenSpan);
    }

    public static JsonElement FromStringMap(IReadOnlyDictionary<string, string> entries)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in entries)
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
        }

        return JsonElement.Parse(buffer.WrittenSpan);
    }

    public static JsonElement FromNode(JsonNode? node)
    {
        return node is null ? Null : JsonSerializer.SerializeToElement(node, CommonJsonContext.Default.JsonNode);
    }

    public static JsonNode? ToNode(JsonElement element)
    {
        return element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null
            : JsonSerializer.SerializeToNode(element, CommonJsonContext.Default.JsonElement);
    }

    public static JsonNode? ToNode(JsonElement? element)
    {
        return element.HasValue ? ToNode(element.Value) : null;
    }

    public static string ToCanonicalJson(JsonElement element)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, element);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var properties = new List<JsonProperty>();
                foreach (var property in element.EnumerateObject())
                {
                    properties.Add(property);
                }

                properties.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                foreach (var property in properties)
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
