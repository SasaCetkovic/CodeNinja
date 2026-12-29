using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Cli;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(JsonLineStartEvent), "start")]
[JsonDerivedType(typeof(JsonLineToolCallEvent), "toolCall")]
[JsonDerivedType(typeof(JsonLineToolResultEvent), "toolResult")]
[JsonDerivedType(typeof(JsonLineAssistantEvent), "assistant")]
[JsonDerivedType(typeof(JsonLineSubagentStartEvent), "subagentStart")]
[JsonDerivedType(typeof(JsonLineSubagentFinishEvent), "subagentFinish")]
[JsonDerivedType(typeof(JsonLineUsageEvent), "usage")]
[JsonDerivedType(typeof(JsonLineHandoffEvent), "handoff")]
[JsonDerivedType(typeof(JsonLineGoalEvent), "goal")]
[JsonDerivedType(typeof(JsonLineQuestionAskedEvent), "questionAsked")]
[JsonDerivedType(typeof(JsonLineQuestionResolvedEvent), "questionResolved")]
[JsonDerivedType(typeof(JsonLineResultEvent), "result")]
[JsonDerivedType(typeof(JsonLineErrorEvent), "error")]
internal closed record JsonLineEvent;

internal sealed record JsonLineStartEvent(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("mode")] string Mode) : JsonLineEvent;

internal sealed record JsonLineToolCallEvent(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("input")] JsonElement Input,
    [property: JsonPropertyName("agentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentId = null) : JsonLineEvent;

internal sealed record JsonLineToolResultEvent(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("result")] string Result,
    [property: JsonPropertyName("agentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentId = null) : JsonLineEvent;

internal sealed record JsonLineAssistantEvent(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("reasoning")] string? Reasoning) : JsonLineEvent;

internal sealed record JsonLineSubagentStartEvent(
    [property: JsonPropertyName("agentId")] string AgentId,
    [property: JsonPropertyName("parentCallId")] string? ParentCallId,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("wokenBy"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? WokenBy = null) : JsonLineEvent;

internal sealed record JsonLineSubagentFinishEvent(
    [property: JsonPropertyName("agentId")] string AgentId,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("toolCalls")] int ToolCalls) : JsonLineEvent;

internal sealed record JsonLineUsageEvent(
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("finishReason")] string? FinishReason,
    [property: JsonPropertyName("inputTokens")] long? InputTokens,
    [property: JsonPropertyName("cachedInputTokens")] long? CachedInputTokens,
    [property: JsonPropertyName("outputTokens")] long? OutputTokens,
    [property: JsonPropertyName("reasoningTokens")] long? ReasoningTokens,
    [property: JsonPropertyName("cacheWriteTokens")] long? CacheWriteTokens,
    [property: JsonPropertyName("costUsd")] decimal? CostUsd,
    [property: JsonPropertyName("rateVersion")] int? RateVersion,
    [property: JsonPropertyName("requestId")] Guid? RequestId,
    [property: JsonPropertyName("sessionId")] string? SessionId,
    [property: JsonPropertyName("profile")] string? Profile,
    [property: JsonPropertyName("provider")] string? Provider,
    [property: JsonPropertyName("purpose")] string? Purpose,
    [property: JsonPropertyName("agentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentId = null) : JsonLineEvent;

internal sealed record JsonLineHandoffEvent(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To) : JsonLineEvent;

internal sealed record JsonLineGoalEvent(
    [property: JsonPropertyName("verdict")] string Verdict,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("turns")] int Turns) : JsonLineEvent;

internal sealed record JsonLineQuestionAskedEvent(
    [property: JsonPropertyName("agentId")] string AgentId,
    [property: JsonPropertyName("callId")] string? CallId,
    [property: JsonPropertyName("question")] string Question) : JsonLineEvent;

internal sealed record JsonLineQuestionResolvedEvent(
    [property: JsonPropertyName("agentId")] string AgentId,
    [property: JsonPropertyName("callId")] string? CallId,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("answer")] string? Answer) : JsonLineEvent;

internal sealed record JsonLineResultEvent(
    [property: JsonPropertyName("text")] string Text) : JsonLineEvent;

internal sealed record JsonLineErrorEvent(
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("canceled")] bool Canceled) : JsonLineEvent;

internal sealed record InteractiveRelayRequestDto(
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("hook")] JsonElement Hook);

internal sealed record InteractiveRelayReplyDto(
    [property: JsonPropertyName("output")] string? Output);

internal sealed record ClaudeHookDenySpecific(
    [property: JsonPropertyName("hookEventName")] string HookEventName,
    [property: JsonPropertyName("permissionDecision")] string PermissionDecision,
    [property: JsonPropertyName("permissionDecisionReason")] string PermissionDecisionReason);

internal sealed record ClaudeHookDenyReply(
    [property: JsonPropertyName("hookSpecificOutput")] ClaudeHookDenySpecific HookSpecificOutput);

internal sealed record ClaudeHookContextSpecific(
    [property: JsonPropertyName("hookEventName")] string HookEventName,
    [property: JsonPropertyName("additionalContext")] string AdditionalContext);

internal sealed record ClaudeHookContextReply(
    [property: JsonPropertyName("hookSpecificOutput")] ClaudeHookContextSpecific HookSpecificOutput);

internal sealed record ClaudeHookBlockReply(
    [property: JsonPropertyName("decision")] string Decision,
    [property: JsonPropertyName("reason")] string Reason);

internal sealed record ClaudeHookCommandDto(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("timeout")] int Timeout);

internal sealed record ClaudeHookMatcherDto(
    [property: JsonPropertyName("matcher"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Matcher,
    [property: JsonPropertyName("hooks")] ClaudeHookCommandDto[] Hooks);

internal sealed record ClaudeSettingsPayloadDto(
    [property: JsonPropertyName("hooks")] Dictionary<string, ClaudeHookMatcherDto[]> Hooks);

internal sealed record QuestionForkResolvedDto(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("agent")] string Agent,
    [property: JsonPropertyName("question")] string Question,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("answer")] string? Answer);

internal sealed record QuestionForkPayloadDto(
    [property: JsonPropertyName("agent")] string Agent,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("resolved")] List<QuestionForkResolvedDto> Resolved,
    [property: JsonPropertyName("question")] string Question);

internal sealed record QuestionFollowUpPayloadDto(
    [property: JsonPropertyName("line")] string Line);

internal sealed record ToolEstimateDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("parameters")] JsonElement Parameters);

[JsonSerializable(typeof(TurnManifest))]
[JsonSerializable(typeof(TurnRecovery))]
[JsonSerializable(typeof(JsonLineEvent))]
[JsonSerializable(typeof(InteractiveRelayRequestDto))]
[JsonSerializable(typeof(InteractiveRelayReplyDto))]
[JsonSerializable(typeof(ClaudeHookDenyReply))]
[JsonSerializable(typeof(ClaudeHookContextReply))]
[JsonSerializable(typeof(ClaudeHookBlockReply))]
[JsonSerializable(typeof(ClaudeSettingsPayloadDto))]
[JsonSerializable(typeof(QuestionForkPayloadDto))]
[JsonSerializable(typeof(QuestionFollowUpPayloadDto))]
[JsonSerializable(typeof(ToolEstimateDto))]
internal sealed partial class CliJsonContext : JsonSerializerContext
{
    public static CliJsonContext Relaxed { get; } = new(JsonText.CreateRelaxedOptions());
}
