using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CodeNinja.Utilities;

/// <summary>
///     Source-generated metadata for the BCL types any component serializes: primitives, strings and string lists,
///     string-keyed dictionaries and JSON elements and nodes. Reflection-based System.Text.Json is off in the product
///     (<c>docs/native-aot.md</c>), so every serializer call names a compile-time generated <c>JsonTypeInfo&lt;T&gt;</c>
///     property; a component's own types live in that component's context.
/// </summary>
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
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(JsonElement?))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
internal sealed partial class CommonJsonContext : JsonSerializerContext
{
    /// <summary>Compact JSON with relaxed escaping (<see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping" />).</summary>
    public static CommonJsonContext Relaxed { get; } = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    /// <summary>Default escaping with trailing commas allowed (for wire tool-call argument objects).</summary>
    public static CommonJsonContext AllowTrailingCommas { get; } = new(new JsonSerializerOptions
    {
        AllowTrailingCommas = true
    });
}

