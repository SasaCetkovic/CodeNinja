using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
///     How a call that passed through the choke point ended, as <see cref="ToolInvoker.CallCompleted" /> reports it (FR21).
/// </summary>
public enum ToolCallOutcome
{
    /// <summary>The result does not start with <c>error:</c> and nothing blocked the call.</summary>
    Succeeded,

    /// <summary>
    ///     The result starts with <c>error:</c> and no hook blocked the call: invalid arguments, a tool error, an
    ///     exception, a timeout, conflicting <c>updatedInput</c> or cancellation.
    /// </summary>
    Failed,

    /// <summary>The mode gate refused the call, before or after a hook rewrote its input; the tool never ran.</summary>
    BlockedByGate,

    /// <summary>
    ///     A <c>PreToolUse</c> hook blocked the call before it ran, or a <c>PostToolUse</c> hook blocked the result
    ///     of a call that ran, whether or not the tool's own result was an <c>error:</c>.
    /// </summary>
    BlockedByHook,

    /// <summary>
    ///     The model already made this exact call (same tool, same arguments) the profile's <c>loopLimit</c> times
    ///     in a row, so it was not run: no validation, gate, hook or tool ran.
    /// </summary>
    StoppedRepeated
}

/// <summary>
///     The text of a successful <c>Write</c>, <c>Edit</c> or <c>Delete</c> target just before and just after the tool ran.
/// </summary>
/// <param name="FilePath">The target's full path.</param>
/// <param name="Before">The text before the call; null when the file did not exist.</param>
/// <param name="After">The text after the call; empty for a deleted file.</param>
public sealed record ToolFileChange(string FilePath, string? Before, string After);

/// <summary>
///     A call about to run: raised after validation, the mode gate and <c>PreToolUse</c>, just before the tool is invoked.
/// </summary>
/// <param name="Context">The invocation context; one instance per call, so it identifies the call.</param>
/// <param name="Function">The tool being invoked.</param>
/// <param name="Arguments">The arguments the tool runs with, including a hook's <c>updatedInput</c>.</param>
public sealed record ToolCallStarted(FunctionInvocationContext Context, AIFunction Function, AIFunctionArguments Arguments);

/// <summary>
///     A finished call, raised once per call on every path, including calls that never started and cancellation.
/// </summary>
/// <param name="Context">The invocation context; the same instance as the call's <see cref="ToolCallStarted" />.</param>
/// <param name="Function">The tool that was called.</param>
/// <param name="Arguments">The arguments the call ran with, or the last arguments it had when it never started.</param>
/// <param name="Started">True when <see cref="ToolInvoker.CallStarted" /> was reached for this call.</param>
/// <param name="Outcome">How the call ended.</param>
/// <param name="Reason">
///     The gate's or hook's reason for <see cref="ToolCallOutcome.BlockedByGate" /> and
///     <see cref="ToolCallOutcome.BlockedByHook" />, or <c>repeated N times</c> (N the limit) for
///     <see cref="ToolCallOutcome.StoppedRepeated" />; otherwise null.
/// </param>
/// <param name="Result">The result text exactly as the model receives it.</param>
/// <param name="Change">
///     The target's text before and after a <c>Write</c>, <c>Edit</c> or <c>Delete</c> whose tool result
///     was not <c>error:</c>, read just before the tool runs and just after it returns (before <c>PostToolUse</c>; a
///     deleted file reads as empty); null for a <c>Delete</c> of a symbolic link, for other
///     calls or when either read failed, timed out or was canceled, was not started because the invoker's
///     <see cref="DisplayReadBudget" /> already had <see cref="DisplayReadBudget.MaxOutstanding" /> reads running, or found
///     the target over <see cref="DisplayReadBudget.MaxBytes" />.
/// </param>
public sealed record ToolCallCompleted(
    FunctionInvocationContext Context,
    AIFunction Function,
    AIFunctionArguments Arguments,
    bool Started,
    ToolCallOutcome Outcome,
    string? Reason,
    string Result,
    ToolFileChange? Change);
