namespace CodeNinja.Decisions;

/// <summary>
///     Runs decision points fail-open (<see cref="DecisionRunner" />). The Search, Agents, Skills and Hooks points and their
///     services take this seam, never an engine.
/// </summary>
public interface IDecisionRunner
{
    /// <summary>
    ///     Whether <paramref name="point" /> may ask the engine: false when Jev is not enabled (<c>jev.enabled</c> is not
    ///     <c>true</c>), else <c>jev.&lt;point&gt;.enabled</c>, else true.
    /// </summary>
    bool EnabledFor<TInput, TResult>(DecisionPoint<TInput, TResult> point);

    /// <summary>
    ///     Runs one decision and logs it once. Never throws for engine failures; only <paramref name="cancellationToken" />
    ///     cancellation propagates as <see cref="OperationCanceledException" />.
    /// </summary>
    Task<Decision<TResult>> RunAsync<TInput, TResult>(DecisionPoint<TInput, TResult> point, TInput input, CancellationToken cancellationToken);
}
