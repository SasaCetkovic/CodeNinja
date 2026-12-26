using System.Collections.Frozen;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Config;

#pragma warning disable SYSLIB1025 // Several events share a kind: each shape is its own event.
#pragma warning disable SYSLIB1015 // Keep model text and hook output out of formatted messages.
public static partial class DiagnosticEvents
{
    // The session log accepts only these event names to exclude unrelated logs, such as component debug messages.
    public static FrozenSet<string> Kinds { get; } = new[]
    {
        "jev", "hook", "retry", "provider", "cache", "mcp", "settings-warning", "baseline-warning", "startupLoadFailed",
        "skill-warning", "agent-warning", "agent-resolution", "agent-runner", "agent-route", "repoMapFailed", "startup-note",
        "loop", "tmux", "chat", "herdr", "question", "recovery"
    }.ToFrozenSet(StringComparer.Ordinal);

    [LoggerMessage(EventId = 1, EventName = "jev", Level = LogLevel.Information, Message = "jev decision")]
    public static partial void Decision(this ILogger logger, IDiagnosticFields record);

    // With seven parameters the generator emits a state struct whose ToString declares
    // an invalid `var event` for {event}. Passing one record avoids that code path.
    [LoggerMessage(EventId = 2, EventName = "hook", Level = LogLevel.Information, Message = "hook ran")]
    public static partial void HookRan(this ILogger logger, IDiagnosticFields record);

    [LoggerMessage(EventId = 3, EventName = "hook", Level = LogLevel.Warning, Message = "hook {event} failed: {error}")]
    public static partial void HookFailed(this ILogger logger, string @event, string error);

    [LoggerMessage(EventId = 4, EventName = "hook", Level = LogLevel.Information,
        Message = "hook {event} not continued: {outcome} ({reason}) after {continuations} of {maxStopContinuations} continuations")]
    public static partial void StopContinuationRefused(this ILogger logger, string @event, string outcome, string reason, int continuations, int maxStopContinuations);

    [LoggerMessage(EventId = 5, EventName = "hook", Level = LogLevel.Warning, Message = "cannot read {file} (key {key}): {error}")]
    public static partial void ClaudeHooksUnreadable(this ILogger logger, string file, string key, string error);

    [LoggerMessage(EventId = 6, EventName = "retry", Level = LogLevel.Warning, Message = "attempt discarded")]
    public static partial void AttemptDiscarded(this ILogger logger, IDiagnosticFields record);

    [LoggerMessage(EventId = 7, EventName = "provider", Level = LogLevel.Information, Message = "provider call")]
    public static partial void ProviderCall(this ILogger logger, IDiagnosticFields record);

    [LoggerMessage(EventId = 8, EventName = "cache", Level = LogLevel.Information, Message = "cache miss: {reason} ({changed})")]
    public static partial void CacheMiss(this ILogger logger, string reason, JsonNode? changed);

    [LoggerMessage(EventId = 9, EventName = "mcp", Level = LogLevel.Warning, Message = "MCP server {server} omitted: {reason}")]
    public static partial void McpServerOmitted(this ILogger logger, string server, string reason);

    [LoggerMessage(EventId = 10, EventName = "mcp", Level = LogLevel.Warning, Message = "MCP server {server}: {reason} {key} in {file}")]
    public static partial void McpUnknownKey(this ILogger logger, string server, string reason, string key, string file);

    // Never log the server's stderr text.
    [LoggerMessage(EventId = 11, EventName = "mcp", Level = LogLevel.Information, Message = "MCP server wrote to stderr")]
    public static partial void McpServerStderr(this ILogger logger, IDiagnosticFields record);

    [LoggerMessage(EventId = 12, EventName = "settings-warning", Level = LogLevel.Warning, Message = "ignored {file}: {key} ({reason})")]
    public static partial void SettingsKeyIgnored(this ILogger logger, string file, string key, string reason);

    [LoggerMessage(EventId = 13, EventName = "baseline-warning", Level = LogLevel.Warning, Message = "{message}")]
    public static partial void BaselineWarning(this ILogger logger, string message);

    [LoggerMessage(EventId = 14, EventName = "startupLoadFailed", Level = LogLevel.Error, Message = "startup load failed: {exception}: {message}")]
    public static partial void StartupLoadFailed(this ILogger logger, string? exception, string message);

    [LoggerMessage(EventId = 15, EventName = "skill-warning", Level = LogLevel.Warning, Message = "{message}")]
    public static partial void SkillWarning(this ILogger logger, string message);

    [LoggerMessage(EventId = 16, EventName = "agent-warning", Level = LogLevel.Warning, Message = "{message}")]
    public static partial void AgentWarning(this ILogger logger, string message);

    [LoggerMessage(EventId = 17, EventName = "agent-resolution", Level = LogLevel.Information,
        Message = "child profile {profile}, effort {effort} (from {profileSource} and {effortSource})")]
    public static partial void AgentResolved(this ILogger logger, string profile, string? effort, string profileSource, string effortSource);

    [LoggerMessage(EventId = 18, EventName = "agent-runner", Level = LogLevel.Information,
        Message = "child runner {runner} ({executable}), mode {mode}, model {model}, effort {effort}")]
    public static partial void AgentRunnerStarted(this ILogger logger, string runner, string executable, string mode, string? model, string? effort);

    [LoggerMessage(EventId = 19, EventName = "agent-route", Level = LogLevel.Warning, Message = "route {outcome}: {error}")]
    public static partial void AgentRouterFault(this ILogger logger, string outcome, string error);

    [LoggerMessage(EventId = 20, EventName = "agent-route", Level = LogLevel.Warning, Message = "route {outcome}: {model}")]
    public static partial void AgentRouteUnknownModel(this ILogger logger, string outcome, string model);

    [LoggerMessage(EventId = 21, EventName = "repoMapFailed", Level = LogLevel.Warning, Message = "repository map failed: {exception}: {message}")]
    public static partial void RepoMapFailed(this ILogger logger, string? exception, string message);

    [LoggerMessage(EventId = 22, EventName = "startup-note", Level = LogLevel.Information, Message = "{message}")]
    public static partial void StartupNote(this ILogger logger, string message);

    [LoggerMessage(EventId = 23, EventName = "loop", Level = LogLevel.Warning,
        Message = "tool call blocked: {tool} repeated {count} times (limit {limit}, profile {profile})")]
    public static partial void LoopStopped(this ILogger logger, string tool, int count, int limit, string? profile);

    [LoggerMessage(EventId = 25, EventName = "tmux", Level = LogLevel.Warning, Message = "tmux {command} failed: {error}")]
    public static partial void TmuxCommandFailed(this ILogger logger, string command, string error);

    [LoggerMessage(EventId = 26, EventName = "chat", Level = LogLevel.Information,
        Message = "chat {event}: agent {agent}, message {messageId}: {detail}")]
    public static partial void ChatEvent(this ILogger logger, string @event, string? agent, long? messageId, string? detail);

    [LoggerMessage(EventId = 27, EventName = "herdr", Level = LogLevel.Warning, Message = "herdr {command} failed: {error}")]
    public static partial void HerdrReportFailed(this ILogger logger, string command, string error);

    // Never include question or answer text in the log, even in detail.
    [LoggerMessage(EventId = 28, EventName = "question", Level = LogLevel.Information,
        Message = "question #{questionId} {agent} call {callId}: verdict {verdict}, escalate {escalate}, source {source}, follow-ups {followUps}: {detail}")]
    public static partial void QuestionSettled(this ILogger logger, long? questionId, string agent, string? callId, string? verdict, string? escalate,
        string source, int? followUps, string? detail);

    // Only controlled labels, never provider bodies or discarded text/reasoning.
    [LoggerMessage(EventId = 29, EventName = "recovery", Level = LogLevel.Information,
        Message = "recovery {cause} attempt {attempt}: {disposition}")]
    public static partial void Recovery(this ILogger logger, string cause, int attempt, string disposition);
}
#pragma warning restore SYSLIB1015
#pragma warning restore SYSLIB1025
