using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
///     The terminal output and cancellation surface the turn loop needs. Owned by Session so the
///     loop does not depend on Cli; Cli's <c>ITerminal</c> extends it.
/// </summary>
public interface ITurnTerminal
{
    /// <summary>
    ///     Writes text directly to standard output.
    /// </summary>
    void Write(string text);

    /// <summary>
    ///     Writes a line of text to standard output.
    /// </summary>
    void WriteLine(string? line = null);

    /// <summary>
    ///     Writes a reasoning delta dimmed while it streams.
    /// </summary>
    void WriteReasoningDelta(string delta);

    /// <summary>
    ///     Collapses the streamed reasoning to one line: `thought for &lt;n&gt;s`.
    /// </summary>
    void CollapseReasoning(TimeSpan duration);

    /// <summary>
    ///     Reports one committed model response: its text (possibly empty) and its reasoning text, null when it had none.
    ///     Called once per committed round, never for a rejected repair attempt. Does nothing by default.
    /// </summary>
    void ResponseCompleted(string text, string? reasoning)
    {
    }

    /// <summary>
    ///     Reports one call committed with <see cref="TurnLoop.NotExecutedResult" />: it never ran (the round limit was
    ///     reached, or the turn was canceled or failed first). Called after the round is committed and before its
    ///     <see cref="ResponseCompleted" />, once per such call in call order. Does nothing by default.
    /// </summary>
    void CallNotExecuted(FunctionCallContent call)
    {
    }

    /// <summary>Warns once after the last permitted tool round, before requesting a final answer without tools.</summary>
    void ToolRoundLimitReached(int limit)
    {
        WriteError(ToolRoundLimitWarning(limit));
    }

    internal static string ToolRoundLimitWarning(int limit)
    {
        return $"warning: Tool round limit reached (tools.maxIterations = {limit}). The final response for this turn will run without tools.";
    }

    /// <summary>
    ///     Writes the line <c>↻ retrying: &lt;reason&gt;</c> to standard output after a rejected attempt.
    /// </summary>
    void WriteRetry(string reason);

    /// <summary>
    ///     Writes an error message to standard error.
    /// </summary>
    void WriteError(string error);

    /// <summary>
    ///     Registers a cancellation token source for an active turn, intercepting Ctrl+C.
    ///     Disposing the returned handle unregisters the turn.
    /// </summary>
    IDisposable RegisterTurnCancellation(CancellationTokenSource cts);
}
