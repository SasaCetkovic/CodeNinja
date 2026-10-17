using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Utilities;

/// <summary>
///     JSON for free-form values, whose runtime type is only known at run time: tool arguments and results, hook payload
///     members, profile extras and diagnostics fields. Reflection-based System.Text.Json is off (<c>docs/native-aot.md</c>),
///     so the shapes such values take are converted here, and anything else needs metadata. The output is what the
///     serializer writes for the same value: strings, booleans and numbers as they are, JSON elements and nodes unchanged,
///     a dictionary as an object with its keys as they are (no naming policy applies to keys), a byte array as base64, any
///     other sequence as an array and an enum as its number.
/// </summary>
public static class JsonFreeForm
{
    /// <summary>Default naming and escaping, with the metadata of <see cref="CommonJsonContext" />.</summary>
    public static JsonSerializerOptions DefaultOptions { get; } = new() { TypeInfoResolver = CommonJsonContext.Default };

    /// <summary>
    ///     <paramref name="value" /> as a JSON node. A type with no shape above is written through the metadata of
    ///     <paramref name="options" /> (default <see cref="DefaultOptions" />), then of <see cref="DefaultOptions" />, which
    ///     also decide its property names. When neither has metadata for it, or for a value inside it, this throws
    ///     <see cref="NotSupportedException" />, as the serializer does for a type its resolver does not cover, so callers
    ///     keep their own fallback; with <paramref name="unknownAsText" /> such a value is written as its text instead, so
    ///     the rest of the value survives.
    /// </summary>
    public static JsonNode? ToNode(object? value, JsonSerializerOptions? options = null, bool unknownAsText = false)
    {
        options ??= DefaultOptions;
        switch (value)
        {
            case null:
                return null;
            case JsonNode node:
                return node.DeepClone();
            case JsonElement element:
                return JsonSerializer.SerializeToNode(element, CommonJsonContext.Default.JsonElement);
            case JsonDocument document:
                return JsonSerializer.SerializeToNode(document.RootElement, CommonJsonContext.Default.JsonElement);
            case string text:
                return JsonValue.Create(text);
            case bool flag:
                return JsonValue.Create(flag);
            case char character:
                return JsonValue.Create(character);
            case byte number:
                return JsonValue.Create(number);
            case sbyte number:
                return JsonValue.Create(number);
            case short number:
                return JsonValue.Create(number);
            case ushort number:
                return JsonValue.Create(number);
            case int number:
                return JsonValue.Create(number);
            case uint number:
                return JsonValue.Create(number);
            case long number:
                return JsonValue.Create(number);
            case ulong number:
                return JsonValue.Create(number);
            case float number:
                return JsonValue.Create(number);
            case double number:
                return JsonValue.Create(number);
            case decimal number:
                return JsonValue.Create(number);
            case byte[] bytes:
                return JsonValue.Create(Convert.ToBase64String(bytes));
            case IDictionary dictionary:
                return FromEntries(dictionary, options, unknownAsText);
            case IEnumerable<KeyValuePair<string, object?>> pairs:
                return FromPairs(pairs, options, unknownAsText);
            case IEnumerable items:
                return FromItems(items, options, unknownAsText);
            case Enum member:
                return FromEnum(member);
        }

        if (options.TryGetTypeInfo(value.GetType(), out var typeInfo) || DefaultOptions.TryGetTypeInfo(value.GetType(), out typeInfo))
        {
            return JsonSerializer.SerializeToNode(value, typeInfo);
        }

        return unknownAsText
            ? JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture))
            : throw new NotSupportedException($"No JSON metadata for type '{value.GetType()}'.");
    }

    /// <summary><paramref name="value" /> as a JSON element, converted as <see cref="ToNode" /> does.</summary>
    public static JsonElement ToElement(object? value, JsonSerializerOptions? options = null, bool unknownAsText = false)
    {
        return JsonSerializer.SerializeToElement(ToNode(value, options, unknownAsText), CommonJsonContext.Default.JsonNode);
    }

    /// <summary>
    ///     <paramref name="value" /> as JSON text, converted as <see cref="ToNode" /> does and written with the escaping and
    ///     indentation of <paramref name="options" />.
    /// </summary>
    public static string ToJsonString(object? value, JsonSerializerOptions? options = null, bool unknownAsText = false)
    {
        return ToNode(value, options, unknownAsText)?.ToJsonString(options ?? DefaultOptions) ?? "null";
    }

    private static JsonObject FromEntries(IDictionary dictionary, JsonSerializerOptions options, bool unknownAsText)
    {
        var json = new JsonObject();
        foreach (DictionaryEntry entry in dictionary)
        {
            json[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = ToNode(entry.Value, options, unknownAsText);
        }

        return json;
    }

    private static JsonObject FromPairs(IEnumerable<KeyValuePair<string, object?>> pairs, JsonSerializerOptions options, bool unknownAsText)
    {
        var json = new JsonObject();
        foreach (var (key, item) in pairs)
        {
            json[key] = ToNode(item, options, unknownAsText);
        }

        return json;
    }

    private static JsonArray FromItems(IEnumerable items, JsonSerializerOptions options, bool unknownAsText)
    {
        var json = new JsonArray();
        foreach (var item in items)
        {
            json.Add(ToNode(item, options, unknownAsText));
        }

        return json;
    }

    private static JsonValue FromEnum(Enum member)
    {
        return Type.GetTypeCode(Enum.GetUnderlyingType(member.GetType())) is TypeCode.Byte or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64
            ? JsonValue.Create(Convert.ToUInt64(member, CultureInfo.InvariantCulture))
            : JsonValue.Create(Convert.ToInt64(member, CultureInfo.InvariantCulture));
    }
}
