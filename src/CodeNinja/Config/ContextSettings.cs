using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// Require growth past the starting fill to avoid repeated handoffs when a fresh session already exceeds the threshold.
public record ContextSettings(
    [property: JsonPropertyName("warnPercent")] int? WarnPercent = null,
    [property: JsonPropertyName("handoffPercent")] int? HandoffPercent = null,
    [property: JsonPropertyName("maxHandoffs")] int? MaxHandoffs = null,
    [property: JsonPropertyName("modelMeter")] bool? ModelMeter = null,
    [property: JsonPropertyName("archive")] bool? Archive = null)
{
    public const int DefaultWarnPercent = 60;

    public const int DefaultHandoffPercent = 80;

    public const int DefaultMaxHandoffs = 3;
}
