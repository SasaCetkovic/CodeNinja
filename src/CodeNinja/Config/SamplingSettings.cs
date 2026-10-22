using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Model sampling parameters (temperature, top_p, top_k).
/// </summary>
public record SamplingSettings([property: JsonPropertyName("temperature")] double? Temperature = null, [property: JsonPropertyName("topP")] double? TopP = null, [property: JsonPropertyName("topK")] int? TopK = null);