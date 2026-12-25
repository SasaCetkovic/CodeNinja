namespace CodeNinja.Exceptions;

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
