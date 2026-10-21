namespace CodeNinja.Exceptions;

/// <summary>
///     A failed decision engine call. <see cref="StatusCode" /> is set for a non-2xx response and null for a malformed one;
///     <see cref="RetryAfter" /> is the response's <c>Retry-After</c> delay, when it gave one. Messages never carry the API key.
/// </summary>
public class DecisionEngineException : Exception
{
    public DecisionEngineException(string message, int? statusCode = null, Exception? inner = null, TimeSpan? retryAfter = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    public int? StatusCode { get; }

    public TimeSpan? RetryAfter { get; }
}
