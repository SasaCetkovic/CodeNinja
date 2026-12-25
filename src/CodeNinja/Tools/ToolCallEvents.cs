using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>A new file has null <c>Before</c>; a deleted file has empty <c>After</c>.</summary>
public sealed record ToolFileChange(string FilePath, string? Before, string After);

/// <summary>Use the context instance to correlate events for concurrent calls, even with identical arguments.</summary>
public sealed record ToolCallStarted(FunctionInvocationContext Context, AIFunction Function, AIFunctionArguments Arguments);

/// <summary>
///     Blocked or canceled calls can complete without a start event. A null <c>Change</c> does not imply
///     that nothing changed: display reads can fail or exceed their budget, and symlink deletions have no diff.
/// </summary>
public sealed record ToolCallCompleted(
    FunctionInvocationContext Context,
    AIFunction Function,
    AIFunctionArguments Arguments,
    bool Started,
    ToolCallOutcome Outcome,
    string? Reason,
    string Result,
    ToolFileChange? Change);
