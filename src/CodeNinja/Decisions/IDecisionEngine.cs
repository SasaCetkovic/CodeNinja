namespace CodeNinja.Decisions;

public interface IDecisionEngine
{
    // Don't retry here. The runner needs the status and Retry-After on DecisionEngineException for shared backoff.
    Task<DecisionResult> AskAsync(DecisionState state, IReadOnlyList<DecisionQuestion> questions, CancellationToken cancellationToken);
}
