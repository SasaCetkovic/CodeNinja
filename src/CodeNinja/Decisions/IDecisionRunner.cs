namespace CodeNinja.Decisions;

// Calling the engine directly would bypass opt-in and fallback handling.
public interface IDecisionRunner
{
    bool EnabledFor<TInput, TResult>(DecisionPoint<TInput, TResult> point);

    // Even an enabled point can be unavailable during backoff or without a key.
    bool CanAsk<TInput, TResult>(DecisionPoint<TInput, TResult> point);

    Task<Decision<TResult>> RunAsync<TInput, TResult>(DecisionPoint<TInput, TResult> point, TInput input, CancellationToken cancellationToken);
}
