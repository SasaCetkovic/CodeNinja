namespace CodeNinja.Enums;

/// <summary>
///     How a call that passed through the choke point ended, as <see cref="Tools.ToolInvoker.CallCompleted" /> reports it.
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
