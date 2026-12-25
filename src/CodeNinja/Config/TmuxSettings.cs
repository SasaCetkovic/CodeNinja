using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// StatusPane is independent of Enabled, which only controls agent and chat panes.
public record TmuxSettings(
    [property: JsonPropertyName("enabled")] bool? Enabled = null,
    [property: JsonPropertyName("statusPane")] bool? StatusPane = null);
