using System.Text.Encodings.Web;
using System.Text.Json;

namespace CodeNinja.Config;

/// <summary>Serializer options shared across components (B10).</summary>
public static class JsonText
{
    /// <summary>
    ///     Compact JSON with relaxed escaping: non-ASCII letters and characters such as <c>&lt;</c>, <c>&amp;</c> and
    ///     <c>'</c> are written as they are, so model-facing and hand-read text stays readable. Control characters,
    ///     line breaks included, are still escaped, so a value stays on one line.
    /// </summary>
    public static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
