using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Utilities;

namespace CodeNinja.Config;

/// <summary>Serializer options shared across components.</summary>
public static class JsonText
{
    /// <summary>
    ///     Compact JSON with relaxed escaping: non-ASCII letters and characters such as <c>&lt;</c>, <c>&amp;</c> and
    ///     <c>'</c> are written as they are, so model-facing and hand-read text stays readable. Control characters,
    ///     line breaks included, are still escaped, so a value stays on one line. The metadata covers the BCL types of
    ///     <see cref="CommonJsonContext" />; <see cref="RelaxedWith" /> adds a component's own.
    /// </summary>
    public static readonly JsonSerializerOptions Relaxed = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = CommonJsonContext.Default
    };

    private static readonly JsonTypeInfo<string?> _relaxedString = Relaxed.TypeInfo<string?>();

    /// <summary><see cref="Relaxed" /> with <paramref name="resolver" />'s metadata ahead of the BCL types.</summary>
    public static JsonSerializerOptions RelaxedWith(IJsonTypeInfoResolver resolver)
    {
        return new JsonSerializerOptions(Relaxed) { TypeInfoResolver = JsonTypeInfoResolver.Combine(resolver, CommonJsonContext.Default) };
    }

    /// <summary><paramref name="value" /> as a JSON string with <see cref="Relaxed" /> escaping; null is <c>null</c>.</summary>
    public static string Quote(string? value)
    {
        return JsonSerializer.Serialize(value, _relaxedString);
    }
}
