using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Tests;

internal static class TestJson
{
    /// <summary>
    /// Reflection-based options for test-side JSON. Tests may use reflection, but the test host runs with reflection-based
    /// System.Text.Json off, like the product (docs/native-aot.md), so every test-side call passes these options explicitly.
    /// </summary>
    public static readonly JsonSerializerOptions Options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
}
