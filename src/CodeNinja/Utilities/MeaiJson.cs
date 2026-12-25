using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeNinja.Utilities;

// MEAI types tool arguments and results as object. Persistence cannot rely on reflection or call arbitrary ToString() methods.
// Only recordings and rejected-call history may use placeholders. Tool validation and execution need the original values.
public static class MeaiJson
{
    public const string UnsupportedTypeProperty = "$unsupportedType";

    private static readonly JsonWriterOptions _relaxedWriter = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        WriteValueCore(writer, value, allowUnsupportedPlaceholder: false);
    }

    public static JsonElement ToElement(object? value)
    {
        return ToElementCore(value, allowUnsupportedPlaceholder: false);
    }

    public static JsonElement ArgumentsToElement(IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        return ArgumentsToElementCore(arguments, allowUnsupportedPlaceholder: false);
    }

    public static JsonElement ArgumentsToRecordedElement(IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        return ArgumentsToElementCore(arguments, allowUnsupportedPlaceholder: true);
    }

    public static string ToJsonString(object? value, bool relaxed = false)
    {
        return ToJsonStringCore(value, relaxed, allowUnsupportedPlaceholder: false);
    }

    public static string ToRecordedJsonString(object? value, bool relaxed = false)
    {
        return ToJsonStringCore(value, relaxed, allowUnsupportedPlaceholder: true);
    }

    public static string ArgumentsToJsonString(IEnumerable<KeyValuePair<string, object?>>? arguments, bool relaxed = false)
    {
        if (arguments is null)
        {
            return "{}";
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, relaxed ? _relaxedWriter : default))
        {
            WritePairs(writer, arguments, allowUnsupportedPlaceholder: false);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string ResultToString(object? result, bool relaxed = false)
    {
        return result switch
        {
            null => string.Empty,
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
            _ => ToJsonString(result, relaxed)
        };
    }

    public static Dictionary<string, object?>? NormalizeArguments(
        IDictionary<string, object?>? arguments,
        bool allowUnsupportedPlaceholder = false)
    {
        if (arguments is null)
        {
            return null;
        }

        var normalized = new Dictionary<string, object?>(arguments.Count, StringComparer.Ordinal);
        foreach (var (key, value) in arguments)
        {
            normalized[key] = value is null ? null : ToElementCore(value, allowUnsupportedPlaceholder);
        }

        return normalized;
    }

    public static object? NormalizeValue(object? value, bool allowUnsupportedPlaceholder = false)
    {
        return value switch
        {
            null => null,
            string => value,
            JsonElement { ValueKind: not JsonValueKind.Undefined } element => element.Clone(),
            _ => ToElementCore(value, allowUnsupportedPlaceholder)
        };
    }

    public static bool IsNormalizedValue(object? value)
    {
        return value is null or string or JsonElement { ValueKind: not JsonValueKind.Undefined };
    }

    private static JsonElement ToElementCore(object? value, bool allowUnsupportedPlaceholder)
    {
        if (value is JsonElement element && element.ValueKind != JsonValueKind.Undefined)
        {
            return element.Clone();
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteValueCore(writer, value, allowUnsupportedPlaceholder);
        }

        return JsonElement.Parse(buffer.WrittenSpan);
    }

    private static JsonElement ArgumentsToElementCore(
        IEnumerable<KeyValuePair<string, object?>>? arguments,
        bool allowUnsupportedPlaceholder)
    {
        if (arguments is null)
        {
            return JsonValues.EmptyObject;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WritePairs(writer, arguments, allowUnsupportedPlaceholder);
        }

        return JsonElement.Parse(buffer.WrittenSpan);
    }

    private static string ToJsonStringCore(object? value, bool relaxed, bool allowUnsupportedPlaceholder)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, relaxed ? _relaxedWriter : default))
        {
            WriteValueCore(writer, value, allowUnsupportedPlaceholder);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteValueCore(Utf8JsonWriter writer, object? value, bool allowUnsupportedPlaceholder)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case JsonElement element:
                if (element.ValueKind == JsonValueKind.Undefined)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    element.WriteTo(writer);
                }

                return;
            case JsonNode node:
                node.WriteTo(writer);
                return;
            case JsonDocument document:
                document.RootElement.WriteTo(writer);
                return;
            case string text:
                writer.WriteStringValue(text);
                return;
            case bool flag:
                writer.WriteBooleanValue(flag);
                return;
            case char character:
                writer.WriteStringValue([character]);
                return;
            case byte number:
                writer.WriteNumberValue(number);
                return;
            case sbyte number:
                writer.WriteNumberValue(number);
                return;
            case short number:
                writer.WriteNumberValue(number);
                return;
            case ushort number:
                writer.WriteNumberValue(number);
                return;
            case int number:
                writer.WriteNumberValue(number);
                return;
            case uint number:
                writer.WriteNumberValue(number);
                return;
            case long number:
                writer.WriteNumberValue(number);
                return;
            case ulong number:
                writer.WriteNumberValue(number);
                return;
            case float number:
                if (float.IsFinite(number))
                {
                    writer.WriteNumberValue(number);
                }
                else if (allowUnsupportedPlaceholder)
                {
                    WriteUnsupportedPlaceholder(writer, value);
                }
                else
                {
                    throw new NotSupportedException($"Non-finite value of type '{typeof(float)}' has no JSON form.");
                }

                return;
            case double number:
                if (double.IsFinite(number))
                {
                    writer.WriteNumberValue(number);
                }
                else if (allowUnsupportedPlaceholder)
                {
                    WriteUnsupportedPlaceholder(writer, value);
                }
                else
                {
                    throw new NotSupportedException($"Non-finite value of type '{typeof(double)}' has no JSON form.");
                }

                return;
            case decimal number:
                writer.WriteNumberValue(number);
                return;
            case byte[] bytes:
                writer.WriteStringValue(Convert.ToBase64String(bytes));
                return;
            case Guid guid:
                writer.WriteStringValue(guid);
                return;
            case DateTime time:
                writer.WriteStringValue(time);
                return;
            case DateTimeOffset time:
                writer.WriteStringValue(time);
                return;
            case TimeSpan span:
                writer.WriteStringValue(span.ToString("c", CultureInfo.InvariantCulture));
                return;
            case Uri uri:
                writer.WriteStringValue(uri.OriginalString);
                return;
            case IDictionary<string, object?> pairs:
                WritePairs(writer, pairs, allowUnsupportedPlaceholder);
                return;
            case IReadOnlyDictionary<string, object?> pairs:
                WritePairs(writer, pairs, allowUnsupportedPlaceholder);
                return;
            case IDictionary<string, JsonElement> jsonPairs:
                WriteJsonPairs(writer, jsonPairs);
                return;
            case IReadOnlyDictionary<string, JsonElement> jsonPairs:
                WriteJsonPairs(writer, jsonPairs);
                return;
            case IDictionary dictionary:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in dictionary)
                {
                    writer.WritePropertyName(FormatDictionaryKey(entry.Key, allowUnsupportedPlaceholder));
                    WriteValueCore(writer, entry.Value, allowUnsupportedPlaceholder);
                }

                writer.WriteEndObject();
                return;
            case IEnumerable items:
                writer.WriteStartArray();
                foreach (var item in items)
                {
                    WriteValueCore(writer, item, allowUnsupportedPlaceholder);
                }

                writer.WriteEndArray();
                return;
            case Enum member:
                if (IsUnsigned(member))
                {
                    writer.WriteNumberValue(Convert.ToUInt64(member, CultureInfo.InvariantCulture));
                }
                else
                {
                    writer.WriteNumberValue(Convert.ToInt64(member, CultureInfo.InvariantCulture));
                }

                return;
            default:
                if (allowUnsupportedPlaceholder)
                {
                    WriteUnsupportedPlaceholder(writer, value);
                    return;
                }

                throw new NotSupportedException($"Value of type '{value.GetType()}' has no JSON form.");
        }
    }

    private static void WritePairs(
        Utf8JsonWriter writer,
        IEnumerable<KeyValuePair<string, object?>> pairs,
        bool allowUnsupportedPlaceholder)
    {
        writer.WriteStartObject();
        foreach (var (key, item) in pairs)
        {
            writer.WritePropertyName(key);
            WriteValueCore(writer, item, allowUnsupportedPlaceholder);
        }

        writer.WriteEndObject();
    }

    private static void WriteJsonPairs(Utf8JsonWriter writer, IEnumerable<KeyValuePair<string, JsonElement>> pairs)
    {
        writer.WriteStartObject();
        foreach (var (key, item) in pairs)
        {
            writer.WritePropertyName(key);
            if (item.ValueKind == JsonValueKind.Undefined)
            {
                writer.WriteNullValue();
            }
            else
            {
                item.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static string FormatDictionaryKey(object? key, bool allowUnsupportedPlaceholder)
    {
        switch (key)
        {
            case null:
                return string.Empty;
            case string text:
                return text;
            case char or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
                or Guid or DateTime or DateTimeOffset or TimeSpan or Enum:
                return Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty;
            case Uri uri:
                return uri.OriginalString;
            default:
                if (allowUnsupportedPlaceholder)
                {
                    return $"$unsupportedKey:{TypeName(key)}";
                }

                throw new NotSupportedException($"Dictionary key of type '{key.GetType()}' has no JSON form.");
        }
    }

    private static void WriteUnsupportedPlaceholder(Utf8JsonWriter writer, object value)
    {
        writer.WriteStartObject();
        writer.WriteString(UnsupportedTypeProperty, TypeName(value));
        writer.WriteEndObject();
    }

    private static string TypeName(object value)
    {
        var type = value.GetType();
        return type.FullName ?? type.Name;
    }

    private static bool IsUnsigned(Enum member)
    {
        return Type.GetTypeCode(Enum.GetUnderlyingType(member.GetType())) is TypeCode.Byte or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64;
    }
}
