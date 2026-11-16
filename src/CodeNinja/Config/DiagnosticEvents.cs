using System.Collections.Frozen;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Config;

/// <summary>
///     Every diagnostics event, once (Conventions, Logging): the <c>EventName</c> is the line's <c>kind</c>, one of
///     <see cref="Kinds" />, and the message template's placeholders are its fields, camelCase and in the order they are
///     written. A typed record is passed whole, as one <see cref="IDiagnosticFields" /> parameter named <c>record</c>, so
///     the session log sees the record itself and the record writes the fields. Such an event's message is fixed text
///     that leaves the record out, so no formatted message carries a record's content (model text, hook output).
///     Session's <c>SessionLogProvider</c> turns each event into a <c>&lt;sessionId&gt;.log.jsonl</c> line.
/// </summary>
/// <remarks>A kind written in several shapes has one event per shape, all with the kind as their name.</remarks>
#pragma warning disable SYSLIB1025 // Several events share a kind: each shape is its own event.
#pragma warning disable SYSLIB1015 // A record parameter is state, not text: it stays out of the message.
public static partial class DiagnosticEvents
{
    /// <summary>
    ///     The diagnostics kinds, the names of this catalog's events: the session log writes an entry only when its
    ///     <c>EventName</c> is one of them, so other events, such as the components' <c>Debug</c> ones, never reach it.
    /// </summary>
    public static FrozenSet<string> Kinds { get; } = new[]
    {
        "jev", "hook", "retry", "provider", "cache", "mcp", "settings-warning", "baseline-warning", "startupLoadFailed",
        "skill-warning", "agent-warning", "agent-resolution", "agent-runner", "agent-route", "repoMapFailed", "startup-note",
        "loop", "serialization-fallback", "tmux", "chat", "herdr", "question"
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary><c>jev</c>: one decision of a decision point (<c>DecisionLogEntry</c>); the kind keeps its name.</summary>
    [LoggerMessage(EventId = 1, EventName = "jev", Level = LogLevel.Information, Message = "jev decision")]
    public static partial void Decision(this ILogger logger, IDiagnosticFields record);

    /// <summary>
    ///     <c>hook</c>: one hook command ran (<c>HookRunner</c>'s record). Typed, its seven parameters would make
    ///     the generator emit a state struct instead of <c>LoggerMessage.Define</c>, and that struct's
    ///     <c>ToString</c> declares a local named after each placeholder, which does not compile for <c>{event}</c>
    ///     (<c>var event</c>). Events of six parameters or fewer, such as <see cref="HookFailed" />, take
    ///     <c>@event</c>; this one is a record.
    /// </summary>
    [LoggerMessage(EventId = 2, EventName = "hook", Level = LogLevel.Information, Message = "hook ran")]
    public static partial void HookRan(this ILogger logger, IDiagnosticFields record);

    /// <summary><c>hook</c>: the hooks of an event failed before any ran.</summary>
    [LoggerMessage(EventId = 3, EventName = "hook", Level = LogLevel.Warning, Message = "hook {event} failed: {error}")]
    public static partial void HookFailed(this ILogger logger, string @event, string error);

    /// <summary><c>hook</c>: a blocked <c>Stop</c> or <c>SubagentStop</c> is not continued.</summary>
    [LoggerMessage(EventId = 4, EventName = "hook", Level = LogLevel.Information,
        Message = "hook {event} not continued: {outcome} ({reason}) after {continuations} of {maxStopContinuations} continuations")]
    public static partial void StopContinuationRefused(this ILogger logger, string @event, string outcome, string reason, int continuations, int maxStopContinuations);

    /// <summary><c>hook</c>: a Claude settings file's <c>hooks</c> could not be read.</summary>
    [LoggerMessage(EventId = 5, EventName = "hook", Level = LogLevel.Warning, Message = "cannot read {file} (key {key}): {error}")]
    public static partial void ClaudeHooksUnreadable(this ILogger logger, string file, string key, string error);

    /// <summary><c>retry</c>: the repair decorator discarded an attempt (<c>DiscardedAttempt</c>).</summary>
    [LoggerMessage(EventId = 6, EventName = "retry", Level = LogLevel.Warning, Message = "attempt discarded")]
    public static partial void AttemptDiscarded(this ILogger logger, IDiagnosticFields record);

    /// <summary><c>provider</c>: one provider request (<c>ProviderCallRecord</c>).</summary>
    [LoggerMessage(EventId = 7, EventName = "provider", Level = LogLevel.Information, Message = "provider call")]
    public static partial void ProviderCall(this ILogger logger, IDiagnosticFields record);

    /// <summary><c>cache</c>: a resume rebuilt a prefix that differs from the recorded one.</summary>
    [LoggerMessage(EventId = 8, EventName = "cache", Level = LogLevel.Information, Message = "cache miss: {reason} ({changed})")]
    public static partial void CacheMiss(this ILogger logger, string reason, JsonNode? changed);

    /// <summary><c>mcp</c>: an MCP server is left out of the session.</summary>
    [LoggerMessage(EventId = 9, EventName = "mcp", Level = LogLevel.Warning, Message = "MCP server {server} omitted: {reason}")]
    public static partial void McpServerOmitted(this ILogger logger, string server, string reason);

    /// <summary><c>mcp</c>: an <c>.mcp.json</c> server entry has a key CodeNinja does not read.</summary>
    [LoggerMessage(EventId = 10, EventName = "mcp", Level = LogLevel.Warning, Message = "MCP server {server}: {reason} {key} in {file}")]
    public static partial void McpUnknownKey(this ILogger logger, string server, string reason, string key, string file);

    /// <summary><c>mcp</c>: an MCP server wrote to stderr (<c>McpStderrDiagnostic</c>, never the text).</summary>
    [LoggerMessage(EventId = 11, EventName = "mcp", Level = LogLevel.Information, Message = "MCP server wrote to stderr")]
    public static partial void McpServerStderr(this ILogger logger, IDiagnosticFields record);

    /// <summary><c>settings-warning</c>: a project settings key that only user settings may set is ignored.</summary>
    [LoggerMessage(EventId = 12, EventName = "settings-warning", Level = LogLevel.Warning, Message = "ignored {file}: {key} ({reason})")]
    public static partial void SettingsKeyIgnored(this ILogger logger, string file, string key, string reason);

    /// <summary><c>baseline-warning</c>: the <c>/diff</c> baseline of a background start was not recorded.</summary>
    [LoggerMessage(EventId = 13, EventName = "baseline-warning", Level = LogLevel.Warning, Message = "{message}")]
    public static partial void BaselineWarning(this ILogger logger, string message);

    /// <summary><c>startupLoadFailed</c>: the background startup load failed.</summary>
    [LoggerMessage(EventId = 14, EventName = "startupLoadFailed", Level = LogLevel.Error, Message = "startup load failed: {exception}: {message}")]
    public static partial void StartupLoadFailed(this ILogger logger, string? exception, string message);

    /// <summary><c>skill-warning</c>: a skill discovery or body-size warning.</summary>
    [LoggerMessage(EventId = 15, EventName = "skill-warning", Level = LogLevel.Warning, Message = "{message}")]
    public static partial void SkillWarning(this ILogger logger, string message);

    /// <summary><c>agent-warning</c>: an agent-type discovery or reference warning.</summary>
    [LoggerMessage(EventId = 16, EventName = "agent-warning", Level = LogLevel.Warning, Message = "{message}")]
    public static partial void AgentWarning(this ILogger logger, string message);

    /// <summary><c>agent-resolution</c>: the profile and effort a CodeNinja child runs with, and where each came from.</summary>
    [LoggerMessage(EventId = 17, EventName = "agent-resolution", Level = LogLevel.Information,
        Message = "child profile {profile}, effort {effort} (from {profileSource} and {effortSource})")]
    public static partial void AgentResolved(this ILogger logger, string profile, string? effort, string profileSource, string effortSource);

    /// <summary><c>agent-runner</c>: the external CLI a child runs in, with its mode, model and effort.</summary>
    [LoggerMessage(EventId = 18, EventName = "agent-runner", Level = LogLevel.Information,
        Message = "child runner {runner} ({executable}), mode {mode}, model {model}, effort {effort}")]
    public static partial void AgentRunnerStarted(this ILogger logger, string runner, string executable, string mode, string? model, string? effort);

    /// <summary><c>agent-route</c>: the <c>subagent.route</c> router failed, so the child has no route opinion.</summary>
    [LoggerMessage(EventId = 19, EventName = "agent-route", Level = LogLevel.Warning, Message = "route {outcome}: {error}")]
    public static partial void AgentRouterFault(this ILogger logger, string outcome, string error);

    /// <summary>
    ///     <c>agent-route</c>: the routed model names no configured profile (<c>unknown-model</c>) or one the call may not run
    ///     on (<c>ineligible-model</c>), so the child has no route opinion.
    /// </summary>
    [LoggerMessage(EventId = 20, EventName = "agent-route", Level = LogLevel.Warning, Message = "route {outcome}: {model}")]
    public static partial void AgentRouteUnknownModel(this ILogger logger, string outcome, string model);

    /// <summary><c>repoMapFailed</c>: the repository map could not be built, so the session has none.</summary>
    [LoggerMessage(EventId = 21, EventName = "repoMapFailed", Level = LogLevel.Warning, Message = "repository map failed: {exception}: {message}")]
    public static partial void RepoMapFailed(this ILogger logger, string? exception, string message);

    /// <summary><c>startup-note</c>: a note about how the session started, such as the start profile chosen.</summary>
    [LoggerMessage(EventId = 22, EventName = "startup-note", Level = LogLevel.Information, Message = "{message}")]
    public static partial void StartupNote(this ILogger logger, string message);

    /// <summary><c>loop</c>: a repeated tool call was stopped at the profile's <c>loopLimit</c>.</summary>
    [LoggerMessage(EventId = 23, EventName = "loop", Level = LogLevel.Warning,
        Message = "tool call blocked: {tool} repeated {count} times (limit {limit}, profile {profile})")]
    public static partial void LoopStopped(this ILogger logger, string tool, int count, int limit, string? profile);

    /// <summary>
    ///     <c>serialization-fallback</c>: a free-form value of a type no metadata covers was written as its text. The record
    ///     writes <c>type</c> and is an <see cref="IOncePerLogFields" /> keyed by it, so a log records each type once.
    /// </summary>
    [LoggerMessage(EventId = 24, EventName = "serialization-fallback", Level = LogLevel.Warning, Message = "a value was written as text")]
    public static partial void SerializationFallback(this ILogger logger, IOncePerLogFields record);

    /// <summary>
    ///     <c>tmux</c>: a tmux command of the sub-agent panes failed (a non-zero exit, a timeout, or tmux could not start):
    ///     its subcommand and the first line of its stderr or the reason. The sub-agent and the session go on.
    /// </summary>
    [LoggerMessage(EventId = 25, EventName = "tmux", Level = LogLevel.Warning, Message = "tmux {command} failed: {error}")]
    public static partial void TmuxCommandFailed(this ILogger logger, string command, string error);

    /// <summary>
    ///     <c>chat</c>: something about the session chat worth tracing: its <c>event</c> (<c>wake</c>, a wake run started;
    ///     <c>wakeBudget</c>, the first wakeup a window's <c>chat.maxWakeRuns</c> dropped; <c>writeFailed</c>, a post,
    ///     cursor or handoff's carried chat that could not be saved; <c>inboxFailed</c>, the chat pane's inbox could not be
    ///     read; <c>loadSkipped</c>, unreadable lines a loaded chat file skipped; <c>closed</c>, an idle interactive claude
    ///     child's pane was closed; <c>reopenFailed</c>, a mention could not reopen it), the agent it concerns, the message
    ///     id and a detail. The chat and the session go on.
    /// </summary>
    [LoggerMessage(EventId = 26, EventName = "chat", Level = LogLevel.Information,
        Message = "chat {event}: agent {agent}, message {messageId}: {detail}")]
    public static partial void ChatEvent(this ILogger logger, string @event, string? agent, long? messageId, string? detail);

    /// <summary>
    ///     <c>herdr</c>: a report of the REPL's state to Herdr (<c>herdr pane report-agent</c>) failed (a non-zero exit, a
    ///     timeout, or a <c>herdr</c> that could not start): its subcommand and the first line of its stderr or the reason.
    ///     Only a session log's first failure is logged. The session goes on.
    /// </summary>
    [LoggerMessage(EventId = 27, EventName = "herdr", Level = LogLevel.Warning, Message = "herdr {command} failed: {error}")]
    public static partial void HerdrReportFailed(this ILogger logger, string command, string error);

    /// <summary>
    ///     <c>question</c>: a sub-agent's <c>RequestInput</c> question was settled, logged in the session's own (root) log:
    ///     the <c>questionId</c> of its session chat record (null when no record was stored), the asking <c>agent</c>
    ///     (<c>agent-&lt;n&gt;</c>), the call's id, the fork's <c>verdict</c> (<c>answer</c>, <c>askUser</c>,
    ///     <c>unparsable</c> or <c>failed</c>; null when the call was canceled before one), what <c>input.escalate</c>
    ///     decided (<c>escalate</c>: <c>keepDefault</c> or <c>askUser</c>; null when it was not consulted or the call was canceled
    ///     during it), the resolution
    ///     <c>source</c> (<c>fork</c>, <c>operator</c>, <c>default</c>, <c>none</c> or <c>canceled</c>), the lines of the
    ///     question's pane <c>input.reply</c> judged follow-ups (<c>followUps</c>; null when no pane opened) and a
    ///     <c>detail</c>: the one-line error of a failed fork request, or why the user was not asked or did not answer.
    ///     Never the question or answer text.
    /// </summary>
    [LoggerMessage(EventId = 28, EventName = "question", Level = LogLevel.Information,
        Message = "question #{questionId} {agent} call {callId}: verdict {verdict}, escalate {escalate}, source {source}, follow-ups {followUps}: {detail}")]
    public static partial void QuestionSettled(this ILogger logger, long? questionId, string agent, string? callId, string? verdict, string? escalate,
        string source, int? followUps, string? detail);
}
#pragma warning restore SYSLIB1015
#pragma warning restore SYSLIB1025
