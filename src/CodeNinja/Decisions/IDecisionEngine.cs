namespace CodeNinja.Decisions;

/// <summary>
///     A decision engine: answers one batched request per call, with no retries. Jev (<c>Jev/JevClient</c>) is the only
///     one today.
/// </summary>
public interface IDecisionEngine
{
    /// <summary>
    ///     Sends all <paramref name="questions" /> in one request. Throws <see cref="DecisionEngineException" /> on a non-2xx
    ///     status (with its <see cref="DecisionEngineException.StatusCode" /> and any <see cref="DecisionEngineException.RetryAfter" />),
    ///     an unparseable body or a missing or mistyped answer, and <see cref="HttpRequestException" /> on a transport failure;
    ///     cancellation surfaces as <see cref="OperationCanceledException" />.
    /// </summary>
    Task<DecisionResult> AskAsync(DecisionState state, IReadOnlyList<DecisionQuestion> questions, CancellationToken cancellationToken);
}
