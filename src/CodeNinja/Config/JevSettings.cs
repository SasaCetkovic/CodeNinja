using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// Sending data to Jev requires explicit user opt-in. A project may disable requests
// but cannot enable Jev, re-enable a decision point or supply an API key.
public record JevSettings(
    [property: JsonPropertyName("timeout")]
    int? Timeout = 2,
    [property: JsonPropertyName("preview")]
    bool? Preview = false,
    [property: JsonPropertyName("model")]
    string? Model = "jev-latest",
    // Expand only at use and never log the key.
    [property: JsonPropertyName("apiKey")]
    string? ApiKey = "${TYPESAFE_API_KEY}",
    [property: JsonPropertyName("search")]
    JevSearchSettings? Search = null,
    [property: JsonPropertyName("subagent")]
    JevSubagentSettings? Subagent = null,
    [property: JsonPropertyName("skill")]
    JevSkillSettings? Skill = null,
    [property: JsonPropertyName("hook")]
    JevHookSettings? Hook = null,
    [property: JsonPropertyName("enabled")]
    bool? Enabled = null,
    [property: JsonPropertyName("claude")]
    JevClaudeSettings? Claude = null,
    [property: JsonPropertyName("input")]
    JevInputSettings? Input = null,
    [property: JsonPropertyName("agy")]
    JevAgySettings? Agy = null);

public record JevSearchSettings([property: JsonPropertyName("rerank")] JevDecisionPointSettings? Rerank = null);

public record JevSubagentSettings([property: JsonPropertyName("route")] JevDecisionPointSettings? Route = null);

public record JevSkillSettings([property: JsonPropertyName("hint")] JevDecisionPointSettings? Hint = null);

public record JevHookSettings([property: JsonPropertyName("askBrake")] JevDecisionPointSettings? AskBrake = null);

public record JevClaudeSettings([property: JsonPropertyName("dialog")] JevDecisionPointSettings? Dialog = null);

public record JevAgySettings([property: JsonPropertyName("dialog")] JevDecisionPointSettings? Dialog = null);

public record JevInputSettings(
    [property: JsonPropertyName("escalate")]
    JevDecisionPointSettings? Escalate = null,
    [property: JsonPropertyName("reply")]
    JevDecisionPointSettings? Reply = null);

public record JevDecisionPointSettings([property: JsonPropertyName("threshold")] double? Threshold = null, [property: JsonPropertyName("enabled")] bool? Enabled = null);
