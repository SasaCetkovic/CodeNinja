using System.Text.Encodings.Web;
using System.Text.Json;

namespace CodeNinja.Config;

/// <summary>Serializer options shared across components.</summary>
public static class JsonText
{
    /// <summary>
    ///     Compact JSON with relaxed escaping: non-ASCII letters and characters such as <c>&lt;</c>, <c>&amp;</c> and
    ///     <c>'</c> are written as they are, so model-facing and hand-read text stays readable. Control characters,
    ///     line breaks included, are still escaped, so a value stays on one line.
    /// </summary>
    public static readonly JsonSerializerOptions Relaxed = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = CommonJsonContext.Default
    };

    /// <summary>
    ///     Fresh mutable options with <see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping" /> and no resolver, for
    ///     instantiating a component's <see cref="System.Text.Json.Serialization.JsonSerializerContext" /> so callers
    ///     pass compile-time generated <c>JsonTypeInfo&lt;T&gt;</c> properties.
    /// </summary>
    public static JsonSerializerOptions CreateRelaxedOptions()
    {
        return new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
    }

    /// <summary><paramref name="value" /> as a JSON string with <see cref="Relaxed" /> escaping; null is <c>null</c>.</summary>
    public static string Quote(string? value)
    {
        return value is null ? "null" : JsonSerializer.Serialize(value, CommonJsonContext.Relaxed.String);
    }
}
