using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Jev settings. Per-point settings live at <c>jev.&lt;point&gt;</c>: <c>threshold</c> (e.g.
///     <c>jev.subagent.route.threshold</c>) and <c>enabled</c> (e.g. <c>jev.skill.hint.enabled: false</c> turns that point off).
///     <c>ApiKey</c> is a <c>${ENV}</c> reference expanded at use; it is never logged.
///     <c>Enabled</c> (<c>jev.enabled</c>) is the user's opt-in and is off by default: Jev sends nothing unless the merged
///     value is exactly <c>true</c>, and unset or null means off. Only user settings can turn it on; the settings loader
///     ignores, with a warning, a project layer that sets <c>jev.enabled: true</c>, <c>jev.&lt;point&gt;.enabled: true</c>
///     or a non-empty <c>jev.apiKey</c>.
/// </summary>
public record JevSettings(
    [property: JsonPropertyName("timeout")]
    int? Timeout = 2,
    [property: JsonPropertyName("preview")]
    bool? Preview = false,
    [property: JsonPropertyName("model")]
    string? Model = "jev-latest",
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
    JevInputSettings? Input = null);

/// <summary>
///     <c>jev.search.*</c> decision points.
/// </summary>
public record JevSearchSettings([property: JsonPropertyName("rerank")] JevDecisionPointSettings? Rerank = null);

/// <summary>
///     <c>jev.subagent.*</c> decision points.
/// </summary>
public record JevSubagentSettings([property: JsonPropertyName("route")] JevDecisionPointSettings? Route = null);

/// <summary>
///     <c>jev.skill.*</c> decision points.
/// </summary>
public record JevSkillSettings([property: JsonPropertyName("hint")] JevDecisionPointSettings? Hint = null);

/// <summary>
///     <c>jev.hook.*</c> decision points.
/// </summary>
public record JevHookSettings([property: JsonPropertyName("askBrake")] JevDecisionPointSettings? AskBrake = null);

/// <summary>
///     <c>jev.claude.*</c> decision points.
/// </summary>
public record JevClaudeSettings([property: JsonPropertyName("dialog")] JevDecisionPointSettings? Dialog = null);

/// <summary>
///     <c>jev.input.*</c> decision points: <c>escalate</c> (whether a sub-agent's question needs the user) and <c>reply</c>
///     (whether a line typed in a question pane is the answer or a follow-up).
/// </summary>
public record JevInputSettings(
    [property: JsonPropertyName("escalate")]
    JevDecisionPointSettings? Escalate = null,
    [property: JsonPropertyName("reply")]
    JevDecisionPointSettings? Reply = null);

/// <summary>
///     Settings for an individual Jev decision point. <c>Threshold</c> is the minimum confidence in [0, 1];
///     <c>Enabled: false</c> turns the point off so it returns its fallback without a request. Unset means enabled once Jev
///     itself is enabled (<c>jev.enabled</c>); a project layer can set it to <c>false</c> but not to <c>true</c>.
/// </summary>
public record JevDecisionPointSettings([property: JsonPropertyName("threshold")] double? Threshold = null, [property: JsonPropertyName("enabled")] bool? Enabled = null);
