using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Utilities;

/// <summary>
///     Source-generated metadata for the BCL types any component serializes: primitives, strings and string lists,
///     string-keyed dictionaries and JSON elements and nodes. Reflection-based System.Text.Json is off in the product
///     (<c>docs/native-aot.md</c>), so every serializer call names its metadata; a component's own types live in that
///     component's context, which callers combine with this one. Options decide naming and escaping, so one context
///     serves every caller's options.
/// </summary>
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(bool?))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(long?))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(double?))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(Uri))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(List<IReadOnlyList<string>>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(SortedDictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonElement?))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
internal sealed partial class CommonJsonContext : JsonSerializerContext;

/// <summary>Typed access to an options instance's metadata, for the serializer overloads that take a <see cref="JsonTypeInfo{T}" />.</summary>
public static class JsonOptionsExtensions
{
    /// <summary>
    ///     The metadata <paramref name="options" /> resolve for <typeparamref name="T" />, bound to those options (naming,
    ///     escaping, indentation). Throws <see cref="NotSupportedException" /> when its resolver has none.
    /// </summary>
    public static JsonTypeInfo<T> TypeInfo<T>(this JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
    }
}
