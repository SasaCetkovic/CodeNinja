using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Utilities;

namespace CodeNinja.Tests;

internal static class TestJson
{
    /// <summary>
    /// Reflection-based options for test-side JSON. Tests may use reflection, but the test host runs with reflection-based
    /// System.Text.Json off, like the product (docs/native-aot.md), so every test-side call passes these options explicitly.
    /// </summary>
    public static readonly JsonSerializerOptions Options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    private static readonly AsyncLocal<int> _expectedFallbacks = new();

    /// <summary>A type no product metadata covers, whose text is <c>opaque value</c>.</summary>
    public sealed class Opaque
    {
        public string Name => "opaque";

        public override string ToString() => "opaque value";
    }

    /// <summary>
    /// Thrown by an unexpected text fallback. It derives from neither <see cref="InvalidOperationException" /> nor
    /// <see cref="NotSupportedException" />, which product code catches to fall back on its own, so no product catch
    /// swallows it.
    /// </summary>
    public sealed class UnexpectedTextFallbackException(string message) : Exception(message);

    /// <summary>
    /// Allows <see cref="JsonFreeForm" />'s text fallback in this flow until disposed. Outside such a scope the fallback
    /// throws (see <see cref="FailUnexpectedTextFallbacks" />), so a test that hits it deliberately says so.
    /// </summary>
    public static IDisposable ExpectTextFallback()
    {
        var outer = _expectedFallbacks.Value;
        _expectedFallbacks.Value = outer + 1;

        return new Scope(() => _expectedFallbacks.Value = outer);
    }

    /// <summary>
    /// Makes an unknown type that falls back to its text fail the test that hit it, unless the test opened
    /// <see cref="ExpectTextFallback" />: product code reaching the fallback is a missing-metadata bug until a test says
    /// otherwise.
    /// </summary>
    [ModuleInitializer]
    internal static void FailUnexpectedTextFallbacks()
    {
        JsonFreeForm.UnknownTypeObserved = type =>
        {
            if (_expectedFallbacks.Value == 0)
            {
                throw new UnexpectedTextFallbackException(
                    $"'{type}' has no JSON metadata and was written as its text. Add metadata for it, or wrap a test that hits the fallback on purpose in TestJson.ExpectTextFallback().");
            }
        };
    }

    private sealed class Scope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
