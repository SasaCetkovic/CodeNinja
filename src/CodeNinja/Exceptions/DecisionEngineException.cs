namespace CodeNinja.Exceptions;

// Never include the API key in the message.
public class DecisionEngineException : Exception
{
    public DecisionEngineException(string message, int? statusCode = null, Exception? inner = null, TimeSpan? retryAfter = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    // Leave this null for malformed responses so DecisionRunner can distinguish them from HTTP errors.
    public int? StatusCode { get; }

    public TimeSpan? RetryAfter { get; }
}
