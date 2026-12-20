using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Utilities;

/// <summary>
///     Constructors and structural helpers for immutable <see cref="JsonElement" /> values, without reflection or
///     free-form <c>object</c> boxing.
/// </summary>
public static class JsonValues
{
    /// <summary>A JSON <c>null</c> element.</summary>
    public static JsonElement Null { get; } = JsonElement.Parse("null"u8);

    /// <summary>A JSON <c>true</c> element.</summary>
    public static JsonElement True { get; } = JsonElement.Parse("true"u8);

    /// <summary>A JSON <c>false</c> element.</summary>
    public static JsonElement False { get; } = JsonElement.Parse("false"u8);

    /// <summary>An empty JSON object (<c>{}</c>).</summary>
    public static JsonElement EmptyObject { get; } = JsonElement.Parse("{}"u8);

    /// <summary>A JSON string element (or <see cref="Null" /> when <paramref name="value" /> is null).</summary>
    public static JsonElement FromString(string? value)
    {
        return value is null ? Null : JsonSerializer.SerializeToElement(value, CommonJsonContext.Default.String);
    }

    /// <summary>A JSON boolean element.</summary>
    public static JsonElement FromBool(bool value)
    {
        return value ? True : False;
    }

    /// <summary>A JSON number element for an <see cref="int" />.</summary>
    public static JsonElement FromNumber(int value)
    {
        return JsonSerializer.SerializeToElement(value, CommonJsonContext.Default.Int32);
    }

    /// <summary>A JSON number element for a <see cref="long" />.</summary>
    public static JsonElement FromNumber(long value)
    {
        return JsonSerializer.SerializeToElement(value, CommonJsonContext.Default.Int64);
    }

    /// <summary>A JSON number element for a <see cref="double" />.</summary>
    public static JsonElement FromNumber(double value)
    {
        return JsonSerializer.SerializeToElement(value, CommonJsonContext.Default.Double);
    }

    /// <summary>A JSON array of strings.</summary>
    public static JsonElement FromStrings(IReadOnlyList<string> values)
    {
        return JsonSerializer.SerializeToElement(values, CommonJsonContext.Default.IReadOnlyListString);
    }

    /// <summary>A JSON object from string-to-<see cref="JsonElement" /> entries.</summary>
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

    /// <summary>A JSON object from string-to-string entries.</summary>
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

    /// <summary>Detaches <paramref name="node" /> into an immutable <see cref="JsonElement" />.</summary>
    public static JsonElement FromNode(JsonNode? node)
    {
        return node is null ? Null : JsonSerializer.SerializeToElement(node, CommonJsonContext.Default.JsonNode);
    }

    /// <summary>Converts <paramref name="element" /> to a mutable <see cref="JsonNode" />.</summary>
    public static JsonNode? ToNode(JsonElement element)
    {
        return element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null
            : JsonSerializer.SerializeToNode(element, CommonJsonContext.Default.JsonElement);
    }

    /// <summary>Converts <paramref name="element" /> to a mutable <see cref="JsonNode" />, or null when absent.</summary>
    public static JsonNode? ToNode(JsonElement? element)
    {
        return element.HasValue ? ToNode(element.Value) : null;
    }

    /// <summary>
    ///     Writes <paramref name="element" /> in canonical form (object keys sorted ordinally at every depth, compact)
    ///     and returns the UTF-8 JSON string.
    /// </summary>
    public static string ToCanonicalJson(JsonElement element)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, element);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Writes <paramref name="element" /> with object keys sorted ordinally at every depth.</summary>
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
