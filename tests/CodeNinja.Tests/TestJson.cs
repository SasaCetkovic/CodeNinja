using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Tests;

internal static class TestJson
{
    /// <summary>
    /// Reflection-based options for test-side JSON. Tests may use reflection, but the test host runs with reflection-based
    /// System.Text.Json off, like the product (docs/native-aot.md), so test-side reflection calls pass these options explicitly.
    /// </summary>
    public static readonly JsonSerializerOptions Options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    /// <summary>A non-JSON CLR type used by tests asserting strict rejection at the MEAI boundary.</summary>
    public sealed class Opaque
    {
        public string Name => "opaque";

        public override string ToString() => "opaque value";
    }

    /// <summary>Serializes <paramref name="value" /> using test-side reflection options.</summary>
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Serializes <paramref name="value" /> to a <see cref="JsonElement" /> using test-side reflection options.</summary>
    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
}
