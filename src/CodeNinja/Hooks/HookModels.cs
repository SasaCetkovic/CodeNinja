using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CodeNinja.Hooks;

/// <summary>
/// Possible decisions returned by Claude Code hooks.
/// </summary>
public enum HookDecision
{
    Allow,
    Deny,
    Ask
}

/// <summary>
/// Context provided to hook execution.
/// </summary>
public record HookContext(
    string SessionId,
    string TranscriptPath,
    string Cwd,
    string? PermissionMode = null,
    string? ToolName = null,
    object? ToolInput = null,
    object? ToolResponse = null,
    string? Prompt = null,
    string? Source = null,
    bool? StopHookActive = null,
    string? AgentId = null,
    string? AgentTranscriptPath = null,
    IReadOnlyDictionary<string, object?>? ExtraFields = null,
    string? AgentType = null
)
{
    /// <summary>
    /// Effective permission mode string ('default', 'plan', or 'bypassPermissions'); callers map their
    /// agent mode to this primitive (Hooks does not reference Tools). Null means <c>default</c>.
    /// </summary>
    public string EffectivePermissionMode => PermissionMode ?? "default";

    /// <summary>
    /// Formats hook additional context into a &lt;cn-context kind="hook"&gt; block.
    /// </summary>
    public static string FormatHookContextBlock(string content) => HookModels.FormatHookContextBlock(content);
}

/// <summary>
/// Hook identity of a sub-agent (AD-8): the parent's <c>session_id</c>/<c>transcript_path</c> plus the child's
/// <c>agent_id</c>, <c>agent_transcript_path</c> and <c>agent_type</c> (<c>""</c> for an unnamed child).
/// SubagentStop and the child's PreToolUse/PostToolUse hooks all carry this same identity.
/// </summary>
public sealed record HookAgentIdentity(
    string SessionId,
    string TranscriptPath,
    string AgentId,
    string AgentTranscriptPath,
    string AgentType);

/// <summary>
/// Helper utilities for hook context and formatting.
/// </summary>
public static class HookModels
{
    /// <summary>
    /// Formats hook additional context into a &lt;cn-context kind="hook"&gt; block.
    /// One trailing newline of the content is dropped so no blank line precedes the closing tag.
    /// Any closing <c>&lt;/cn-context</c> sequence inside the content (matched case-insensitively) is rewritten to
    /// <c>&lt;\/cn-context</c>, keeping its original casing, so the content cannot close the block early.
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
        return "<cn-context kind=\"hook\">\n" + EscapeContextClosingTags(content) + "\n</cn-context>";
    }

    /// <summary>
    /// Rewrites every closing <c>&lt;/cn-context</c> sequence in <paramref name="content"/> (matched
    /// case-insensitively) to <c>&lt;\/cn-context</c>, keeping its original casing, so content wrapped in a
    /// <c>&lt;cn-context&gt;</c> block cannot close it early. Opening tags and other markup are left untouched.
    /// </summary>
    public static string EscapeContextClosingTags(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return ClosingTagPattern.Replace(content, m => "<\\/" + m.Groups[1].Value);
    }

    private static readonly System.Text.RegularExpressions.Regex ClosingTagPattern = new(
        "</(cn-context)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}

/// <summary>
/// Stdin JSON payload streamed to a hook process.
/// </summary>
public record HookStdinPayload(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("transcript_path")] string TranscriptPath,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("permission_mode")] string PermissionMode,
    [property: JsonPropertyName("hook_event_name")] string HookEventName,
    [property: JsonPropertyName("tool_name")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolName = null,
    [property: JsonPropertyName("tool_input")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? ToolInput = null,
    [property: JsonPropertyName("tool_response")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? ToolResponse = null,
    [property: JsonPropertyName("prompt")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Prompt = null,
    [property: JsonPropertyName("source")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null,
    [property: JsonPropertyName("stop_hook_active")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? StopHookActive = null,
    [property: JsonPropertyName("agent_id")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentId = null,
    [property: JsonPropertyName("agent_transcript_path")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentTranscriptPath = null,
    [property: JsonPropertyName("agent_type")] [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentType = null
);

/// <summary>
/// Raw output from executing a hook subprocess.
/// </summary>
public record HookProcessOutput(
    int? ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut,
    TimeSpan Duration,
    Exception? Exception = null
);

/// <summary>
/// Parsed outcome of an individual hook execution.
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
    string? Stdout
);

/// <summary>
/// Merged decision and context across parallel matching hooks for an event.
/// </summary>
public record MergedHookResult(
    HookDecision? RawDecision,
    HookDecision EffectiveDecision,
    string? Reason,
    string? AdditionalContext,
    JsonElement? UpdatedInput,
    bool HasInputConflict,
    IReadOnlyList<HookResult> Results
)
{
    public bool IsBlocked => EffectiveDecision == HookDecision.Deny;
    public bool HasErrors => Results.Any(r => r.IsError);

    public static MergedHookResult Empty { get; } = new(
        RawDecision: null,
        EffectiveDecision: HookDecision.Allow,
        Reason: null,
        AdditionalContext: null,
        UpdatedInput: null,
        HasInputConflict: false,
        Results: Array.Empty<HookResult>()
    );
}
