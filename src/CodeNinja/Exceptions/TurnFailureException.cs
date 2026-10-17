namespace CodeNinja.Exceptions;

/// <summary>
///     Exception thrown when an SSE stream breaks after the first event has been emitted.
/// </summary>
public class TurnFailureException : Exception
{
    public TurnFailureException()
    {
    }

    public TurnFailureException(string message)
        : base(message)
    {
    }

    public TurnFailureException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
