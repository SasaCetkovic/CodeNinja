using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CodeNinja.Hooks;

public record HookContext(
    string SessionId,
    string TranscriptPath,
    string Cwd,
    string? PermissionMode = null,
    string? ToolName = null,
    JsonElement? ToolInput = null,
    string? ToolResponse = null,
    string? Prompt = null,
    string? Source = null,
    bool? StopHookActive = null,
    string? AgentId = null,
    string? AgentTranscriptPath = null,
    string? AgentType = null)
{
    // Reuse the schema validator's snapshot. For tools without a schema only a matching hook needs JSON.
    internal Lazy<JsonElement>? DeferredToolInput { get; init; }

    public JsonElement? ToolInput
    {
        get => field ?? DeferredToolInput?.Value;
        init;
    } = ToolInput;

    // Callers translate agent modes to strings so Hooks need not reference Tools.
    public string EffectivePermissionMode => PermissionMode ?? "default";

    public static string FormatHookContextBlock(string content)
    {
        return HookModels.FormatHookContextBlock(content);
    }
}

// SubagentStop and the child's tool hooks must agree on the parent session and child agent.
public sealed record HookAgentIdentity(
    string SessionId,
    string TranscriptPath,
    string AgentId,
    string AgentTranscriptPath,
    string AgentType);

public static partial class HookModels
{
    public static string FormatHookContextBlock(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        // The wrapper already adds a newline before the closing tag.
        if (content.EndsWith("\r\n", StringComparison.Ordinal))
        {
            content = content[..^2];
        }
        else if (content.EndsWith('\n'))
        {
            content = content[..^1];
        }

        return "<cn-context kind=\"hook\">\n" + EscapeContextTags(content) + "\n</cn-context>";
    }

    // Untrusted content must not close the context block early or forge a nested block.
    public static string EscapeContextTags(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        return ContextTagPattern().Replace(content, m => "<\\" + m.Groups[1].Value + m.Groups[2].Value);
    }

    [GeneratedRegex("<(/?)(cn-context)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContextTagPattern();
}

// Claude Code omits fields an event doesn't carry rather than sending nulls.
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
public record HookStdinPayload(
    [property: JsonPropertyName("session_id")]
    string SessionId,
    [property: JsonPropertyName("transcript_path")]
    string TranscriptPath,
    [property: JsonPropertyName("cwd")]
    string Cwd,
    [property: JsonPropertyName("permission_mode")]
    string PermissionMode,
    [property: JsonPropertyName("hook_event_name")]
    string HookEventName,
    [property: JsonPropertyName("tool_name")]
    string? ToolName = null,
    [property: JsonPropertyName("tool_input")]
    JsonElement? ToolInput = null,
    [property: JsonPropertyName("tool_response")]
    JsonElement? ToolResponse = null,
    [property: JsonPropertyName("prompt")]
    string? Prompt = null,
    [property: JsonPropertyName("source")]
    string? Source = null,
    [property: JsonPropertyName("stop_hook_active")]
    bool? StopHookActive = null,
    [property: JsonPropertyName("agent_id")]
    string? AgentId = null,
    [property: JsonPropertyName("agent_transcript_path")]
    string? AgentTranscriptPath = null,
    [property: JsonPropertyName("agent_type")]
    string? AgentType = null);

internal sealed record HookRunFields(
    string Event,
    string? Command,
    long DurationMs,
    string Outcome,
    int? ExitCode,
    string? Reason,
    string? Stderr,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Tool) : IDiagnosticFields
{
    public JsonObject ToJsonObject()
    {
        return DiagnosticFields.From(this, HookJsonContext.Diagnostics.HookRunFields);
    }
}

[JsonSerializable(typeof(HookStdinPayload))]
[JsonSerializable(typeof(HookRunFields))]
[JsonSerializable(typeof(AskBrakePoint.State), TypeInfoPropertyName = "AskBrakeState")]
internal sealed partial class HookJsonContext : JsonSerializerContext
{
    public static HookJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());

    public static HookJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}

public record HookProcessOutput(
    int? ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    TimeSpan Duration,
    Exception? Exception = null);

public record HookResult(
    string Command,
    int? ExitCode,
    HookDecision? Decision,
    string? Reason,
    string? AdditionalContext,
    JsonElement? UpdatedInput,
    bool IsError,
    bool TimedOut,
    string Outcome,
    TimeSpan Duration,
    string? Stderr,
    string? Stdout)
{
    public static HookResult Failed(string command, HookProcessOutput output, string? reason)
    {
        return new HookResult(
            command,
            output.ExitCode,
            Decision: null,
            reason,
            AdditionalContext: null,
            UpdatedInput: null,
            IsError: true,
            output.TimedOut,
            output.TimedOut ? "timeout" : "error",
            output.Duration,
            output.Stderr,
            output.Stdout);
    }

    public static HookResult Completed(
        string command,
        HookProcessOutput output,
        string outcome,
        HookDecision? decision = null,
        string? reason = null,
        string? additionalContext = null,
        JsonElement? updatedInput = null)
    {
        return new HookResult(
            command,
            output.ExitCode,
            decision,
            reason,
            additionalContext,
            updatedInput,
            IsError: false,
            TimedOut: false,
            outcome,
            output.Duration,
            output.Stderr,
            output.Stdout);
    }
}

public record MergedHookResult(
    HookDecision? RawDecision,
    HookDecision EffectiveDecision,
    string? Reason,
    string? AdditionalContext,
    JsonElement? UpdatedInput,
    bool HasInputConflict,
    IReadOnlyList<HookResult> Results)
{
    public bool IsBlocked => EffectiveDecision == HookDecision.Deny;

    public static MergedHookResult Empty { get; } = new(
        null,
        HookDecision.Allow,
        null,
        null,
        null,
        HasInputConflict: false,
        Array.Empty<HookResult>());
}