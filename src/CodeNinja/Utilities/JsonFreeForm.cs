using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Utilities;

/// <summary>
///     JSON for free-form values, whose runtime type is only known at run time: tool arguments and results, hook payload
///     members, profile extras and diagnostics fields. Reflection-based System.Text.Json is off (<c>docs/native-aot.md</c>),
///     so exactly these shapes are converted here, as the serializer's default converters write them: null, strings,
///     booleans and numbers as they are; a character as a one-character string; JSON nodes and elements unchanged, and a
///     JSON document as its root element; a byte array as base64; a non-generic <see cref="IDictionary" /> as an object
///     keyed by each key's invariant text; an <c>IDictionary&lt;string, object?&gt;</c> or
///     <c>IReadOnlyDictionary&lt;string, object?&gt;</c> as an object with its keys as they are (no naming policy applies to
///     keys); a <c>KeyValuePair&lt;string, object?&gt;</c> as <c>{"Key":…,"Value":…}</c>, the two names through the options'
///     naming policy; any other sequence as an array, item by item; and an enum always as its number. Every other type
///     goes through metadata (see <see cref="ToNode" />), so the converters the options add, and a polymorphic
///     <c>$type</c> discriminator, apply only there: a sequence of a polymorphic base type is written item by item with
///     each item's own metadata, without the discriminator.
/// </summary>
public static class JsonFreeForm
{
    private static readonly AsyncLocal<FallbackScope?> _fallbackScope = new();

    /// <summary>Default naming and escaping, with the metadata of <see cref="CommonJsonContext" />.</summary>
    public static JsonSerializerOptions DefaultOptions { get; } = new() { TypeInfoResolver = CommonJsonContext.Default };

    /// <summary>
    ///     Called with the value's type each time a value is written as its text because nothing covers its type. Only the
    ///     test host sets it (through <c>InternalsVisibleTo</c>), to fail a test that hits the fallback unexpectedly;
    ///     product code observes through <see cref="ObserveTextFallbacks" /> instead.
    /// </summary>
    internal static Action<Type>? UnknownTypeObserved { get; set; }

    /// <summary>
    ///     Calls <paramref name="observer" /> with the value's type each time this flow (the caller and the tasks it starts)
    ///     writes a value as its text, until the returned scope is disposed. Scopes nest: every open scope of the flow
    ///     observes, the innermost first.
    /// </summary>
    public static IDisposable ObserveTextFallbacks(Action<Type> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var scope = new FallbackScope(observer, _fallbackScope.Value);
        _fallbackScope.Value = scope;

        return scope;
    }

    /// <summary>
    ///     <paramref name="value" /> as a JSON node. A value of none of the shapes above is written through the metadata of
    ///     <paramref name="options" /> (default <see cref="DefaultOptions" />), then of <see cref="DefaultOptions" />, which
    ///     also decide its property names. When neither has metadata for it, or for a value inside it, this throws
    ///     <see cref="NotSupportedException" />, as the serializer does for a type its resolver does not cover, so callers
    ///     keep their own fallback; with <paramref name="unknownAsText" /> a value with no metadata is written as its text
    ///     instead, after the observers are told (<see cref="ObserveTextFallbacks" />, <see cref="UnknownTypeObserved" />),
    ///     so the rest of the value survives. A value inside a type that has metadata is that metadata's to write, so it still
    ///     throws there.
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
            case IDictionary<string, object?> pairs:
                return FromPairs(pairs, options, unknownAsText);
            case IReadOnlyDictionary<string, object?> pairs:
                return FromPairs(pairs, options, unknownAsText);
            case KeyValuePair<string, object?> pair:
                return new JsonObject
                {
                    [PairName("Key", options)] = JsonValue.Create(pair.Key),
                    [PairName("Value", options)] = ToNode(pair.Value, options, unknownAsText)
                };
            case IEnumerable items:
                return FromItems(items, options, unknownAsText);
            case Enum member:
                return FromEnum(member);
        }

        if (TryGetTypeInfo(value, options, out var typeInfo))
        {
            return JsonSerializer.SerializeToNode(value, typeInfo);
        }

        return unknownAsText ? JsonValue.Create(AsText(value)) : throw NoMetadata(value);
    }

    /// <summary>
    ///     Writes <paramref name="value" /> to <paramref name="writer" /> as <see cref="ToNode" /> converts it, with the
    ///     writer's escaping and indentation, without building a node tree first.
    /// </summary>
    public static void WriteTo(Utf8JsonWriter writer, object? value, JsonSerializerOptions? options = null, bool unknownAsText = false)
    {
        ArgumentNullException.ThrowIfNull(writer);
        options ??= DefaultOptions;
        switch (value)
        {
            case null:
                writer.WriteNullValue();

                return;
            case JsonNode node:
                node.WriteTo(writer, options);

                return;
            case JsonElement element:
                element.WriteTo(writer);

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
                writer.WriteNumberValue(number);

                return;
            case double number:
                writer.WriteNumberValue(number);

                return;
            case decimal number:
                writer.WriteNumberValue(number);

                return;
            case byte[] bytes:
                writer.WriteStringValue(Convert.ToBase64String(bytes));

                return;
            case IDictionary dictionary:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in dictionary)
                {
                    writer.WritePropertyName(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty);
                    WriteTo(writer, entry.Value, options, unknownAsText);
                }

                writer.WriteEndObject();

                return;
            case IDictionary<string, object?> pairs:
                WritePairs(writer, pairs, options, unknownAsText);

                return;
            case IReadOnlyDictionary<string, object?> pairs:
                WritePairs(writer, pairs, options, unknownAsText);

                return;
            case KeyValuePair<string, object?> pair:
                writer.WriteStartObject();
                writer.WriteString(PairName("Key", options), pair.Key);
                writer.WritePropertyName(PairName("Value", options));
                WriteTo(writer, pair.Value, options, unknownAsText);
                writer.WriteEndObject();

                return;
            case IEnumerable items:
                writer.WriteStartArray();
                foreach (var item in items)
                {
                    WriteTo(writer, item, options, unknownAsText);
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
        }

        if (TryGetTypeInfo(value, options, out var typeInfo))
        {
            JsonSerializer.Serialize(writer, value, typeInfo);

            return;
        }

        writer.WriteStringValue(unknownAsText ? AsText(value) : throw NoMetadata(value));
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

    private static bool TryGetTypeInfo(object value, JsonSerializerOptions options, out JsonTypeInfo typeInfo)
    {
        return options.TryGetTypeInfo(value.GetType(), out typeInfo!) || DefaultOptions.TryGetTypeInfo(value.GetType(), out typeInfo!);
    }

    // The text fallback, told to every observer first.
    private static string? AsText(object value)
    {
        var type = value.GetType();
        for (var scope = _fallbackScope.Value; scope is not null; scope = scope.Outer)
        {
            scope.Observer(type);
        }

        UnknownTypeObserved?.Invoke(type);

        return Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static NotSupportedException NoMetadata(object value)
    {
        return new NotSupportedException($"No JSON metadata for type '{value.GetType()}'.");
    }

    // The serializer names a pair's members through the naming policy, as it does a property.
    private static string PairName(string name, JsonSerializerOptions options)
    {
        return options.PropertyNamingPolicy?.ConvertName(name) ?? name;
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

    private static void WritePairs(Utf8JsonWriter writer, IEnumerable<KeyValuePair<string, object?>> pairs, JsonSerializerOptions options, bool unknownAsText)
    {
        writer.WriteStartObject();
        foreach (var (key, item) in pairs)
        {
            writer.WritePropertyName(key);
            WriteTo(writer, item, options, unknownAsText);
        }

        writer.WriteEndObject();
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
        return IsUnsigned(member)
            ? JsonValue.Create(Convert.ToUInt64(member, CultureInfo.InvariantCulture))
            : JsonValue.Create(Convert.ToInt64(member, CultureInfo.InvariantCulture));
    }

    private static bool IsUnsigned(Enum member)
    {
        return Type.GetTypeCode(Enum.GetUnderlyingType(member.GetType())) is TypeCode.Byte or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64;
    }

    private sealed class FallbackScope(Action<Type> observer, FallbackScope? outer) : IDisposable
    {
        public Action<Type> Observer => observer;

        public FallbackScope? Outer => outer;

        public void Dispose()
        {
            if (ReferenceEquals(_fallbackScope.Value, this))
            {
                _fallbackScope.Value = outer;
            }
        }
    }
}
