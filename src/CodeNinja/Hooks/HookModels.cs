using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CodeNinja.Hooks;

/// <summary>
///     Context provided to hook execution.
/// </summary>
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
    /// <summary>
    ///     Effective permission mode string ('default', 'plan', or 'bypassPermissions'); callers map their
    ///     agent mode to this primitive (Hooks does not reference Tools). Null means <c>default</c>.
    /// </summary>
    public string EffectivePermissionMode => PermissionMode ?? "default";

    /// <summary>
    ///     Formats hook additional context into a &lt;cn-context kind="hook"&gt; block.
    /// </summary>
    public static string FormatHookContextBlock(string content)
    {
        return HookModels.FormatHookContextBlock(content);
    }
}

/// <summary>
///     Hook identity of a sub-agent: the parent's <c>session_id</c>/<c>transcript_path</c> plus the child's
///     <c>agent_id</c>, <c>agent_transcript_path</c> and <c>agent_type</c> (<c>""</c> for an unnamed child).
///     SubagentStop and the child's PreToolUse/PostToolUse hooks all carry this same identity.
/// </summary>
public sealed record HookAgentIdentity(
    string SessionId,
    string TranscriptPath,
    string AgentId,
    string AgentTranscriptPath,
    string AgentType);

/// <summary>
///     Helper utilities for hook context and formatting.
/// </summary>
public static partial class HookModels
{
    /// <summary>
    ///     Formats hook additional context into a &lt;cn-context kind="hook"&gt; block.
    ///     One trailing newline of the content is dropped so no blank line precedes the closing tag.
    ///     The content is escaped via <see cref="EscapeContextTags" />: closing <c>&lt;/cn-context</c> and opening
    ///     <c>&lt;cn-context</c> sequences (matched case-insensitively, original casing kept) become
    ///     <c>&lt;\/cn-context</c> and <c>&lt;\cn-context</c>, so the content can neither close the block early nor
    ///     forge a nested context block.
    /// </summary>
    public static string FormatHookContextBlock(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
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

    /// <summary>
    ///     Rewrites every closing <c>&lt;/cn-context</c> sequence in <paramref name="content" /> to
    ///     <c>&lt;\/cn-context</c> and every opening <c>&lt;cn-context</c> sequence to <c>&lt;\cn-context</c>
    ///     (matched case-insensitively and culture-invariantly, keeping the original casing), so content wrapped in a
    ///     <c>&lt;cn-context&gt;</c> block can neither close it early nor forge a nested-looking context block.
    ///     Neither escaped form contains a real tag sequence. Other markup, backslashes and <c>cn-context</c> text not
    ///     preceded by <c>&lt;</c> are left untouched.
    /// </summary>
    public static string EscapeContextTags(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        return ContextTagPattern().Replace(content, m => "<\\" + m.Groups[1].Value + m.Groups[2].Value);
    }

    [GeneratedRegex("<(/?)(cn-context)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ContextTagPattern();
}

/// <summary>
///     Stdin JSON payload streamed to a hook process. A null member is left out, as Claude Code leaves out the fields an
///     event does not carry.
/// </summary>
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

/// <summary>The fields of one hook run's <c>hook</c> diagnostics event.</summary>
internal sealed record HookRunFields(
    string Event,
    string? Command,
    long DurationMs,
    string Outcome,
    int? ExitCode,
    string? Reason,
    string? Stderr) : IDiagnosticFields
{
    public JsonObject ToJsonObject()
    {
        return DiagnosticFields.From(this, HookJsonContext.Diagnostics.HookRunFields);
    }
}

/// <summary>
///     Source-generated serialization metadata for Hooks: <see cref="HookStdinPayload" />, <see cref="HookRunFields" />
///     and <see cref="AskBrakePoint.State" />.
/// </summary>
[JsonSerializable(typeof(HookStdinPayload))]
[JsonSerializable(typeof(HookRunFields))]
[JsonSerializable(typeof(AskBrakePoint.State), TypeInfoPropertyName = "AskBrakeState")]
internal sealed partial class HookJsonContext : JsonSerializerContext
{
    /// <summary>Decision request options (relaxed escaping) with this context's metadata.</summary>
    public static HookJsonContext Wire { get; } = new(JsonText.CreateRelaxedOptions());

    /// <summary>Diagnostics field options (camelCase) with this context's metadata.</summary>
    public static HookJsonContext Diagnostics { get; } = new(DiagnosticFields.CreateOptions());
}

/// <summary>
///     Raw output from executing a hook subprocess.
/// </summary>
public record HookProcessOutput(
    int? ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    TimeSpan Duration,
    Exception? Exception = null);

/// <summary>
///     Parsed outcome of an individual hook execution.
/// </summary>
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
    /// <summary>
    ///     A non-blocking error with <paramref name="reason" />: outcome <c>timeout</c> when <paramref name="output" /> timed
    ///     out, else <c>error</c>, with no decision, context or input change.
    /// </summary>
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

    /// <summary>A run that completed and was read: a decision, context or input change, under <paramref name="outcome" />.</summary>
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

/// <summary>
///     Merged decision and context across parallel matching hooks for an event.
/// </summary>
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