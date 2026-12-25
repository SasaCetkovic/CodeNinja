using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record ClaudeSettings([property: JsonPropertyName("hooks")] bool? Hooks = true, [property: JsonPropertyName("skills")] bool? Skills = true, [property: JsonPropertyName("agents")] bool? Agents = true);
