using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record HookSettings(
    [property: JsonPropertyName("askDefault")]
    string? AskDefault = "allow",
    [property: JsonPropertyName("maxStopContinuations")]
    int? MaxStopContinuations = 3,
    [property: JsonPropertyName("sessionStart")]
    List<HookMatcherEntry>? SessionStart = null,
    [property: JsonPropertyName("userPromptSubmit")]
    List<HookMatcherEntry>? UserPromptSubmit = null,
    [property: JsonPropertyName("preToolUse")]
    List<HookMatcherEntry>? PreToolUse = null,
    [property: JsonPropertyName("postToolUse")]
    List<HookMatcherEntry>? PostToolUse = null,
    [property: JsonPropertyName("stop")]
    List<HookMatcherEntry>? Stop = null,
    [property: JsonPropertyName("subagentStop")]
    List<HookMatcherEntry>? SubagentStop = null);

public record HookMatcherEntry([property: JsonPropertyName("matcher")] string? Matcher = null, [property: JsonPropertyName("hooks")] List<HookCommandEntry>? Hooks = null);

public record HookCommandEntry([property: JsonPropertyName("type")] string? Type = "command", [property: JsonPropertyName("command")] string? Command = null, [property: JsonPropertyName("timeout")] int? Timeout = null);
