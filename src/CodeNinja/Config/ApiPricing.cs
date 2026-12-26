using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>Operator-supplied USD per million tokens for this profile's provider and model. Never sent to the model.</summary>
public sealed record ApiPricing(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("input")] decimal Input,
    [property: JsonPropertyName("output")] decimal Output,
    [property: JsonPropertyName("cachedInput")] decimal? CachedInput = null,
    [property: JsonPropertyName("cacheWrite")] decimal? CacheWrite = null);
