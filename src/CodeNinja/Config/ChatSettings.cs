using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record ChatSettings(
    [property: JsonPropertyName("maxMessageChars")]
    int? MaxMessageChars = null,
    [property: JsonPropertyName("maxMessages")]
    int? MaxMessages = null,
    [property: JsonPropertyName("maxDeliveryMessages")]
    int? MaxDeliveryMessages = null,
    [property: JsonPropertyName("maxWakeRuns")]
    int? MaxWakeRuns = null)
{
    public const int DefaultMaxMessageChars = 4000;

    // Zero disables the session-wide cap, not the per-message or delivery limits.
    public const int DefaultMaxMessages = 0;

    public const int DefaultMaxDeliveryMessages = 20;

    public const int DefaultMaxWakeRuns = 10;

    [JsonIgnore]
    public int EffectiveMaxMessageChars => MaxMessageChars ?? DefaultMaxMessageChars;

    [JsonIgnore]
    public int EffectiveMaxMessages => MaxMessages ?? DefaultMaxMessages;

    [JsonIgnore]
    public int EffectiveMaxDeliveryMessages => MaxDeliveryMessages ?? DefaultMaxDeliveryMessages;

    [JsonIgnore]
    public int EffectiveMaxWakeRuns => MaxWakeRuns ?? DefaultMaxWakeRuns;
}
