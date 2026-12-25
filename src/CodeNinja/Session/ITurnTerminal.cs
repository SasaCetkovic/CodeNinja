using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>Session owns this interface so the turn loop does not depend on Cli.</summary>
public interface ITurnTerminal
{
    void Write(string text);

    void WriteLine(string? line = null);

    void WriteReasoningDelta(string delta);

    void CollapseReasoning(TimeSpan duration);

    /// <summary>Report only committed rounds, never rejected repair attempts.</summary>
    void ResponseCompleted(string text, string? reasoning)
    {
    }

    /// <summary>Report skipped calls in call order after commit and before <see cref="ResponseCompleted" />.</summary>
    void CallNotExecuted(FunctionCallContent call)
    {
    }

    void ToolRoundLimitReached(int limit)
    {
        WriteError(ToolRoundLimitWarning(limit));
    }

    internal static string ToolRoundLimitWarning(int limit)
    {
        return $"warning: Tool round limit reached (tools.maxIterations = {limit}). The final response for this turn will run without tools.";
    }

    void WriteRetry(string reason);

    void WriteError(string error);

    IDisposable RegisterTurnCancellation(CancellationTokenSource cts);
}
