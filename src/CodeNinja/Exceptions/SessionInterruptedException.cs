namespace CodeNinja.Exceptions;

// Deriving from OperationCanceledException would let turn or handoff handlers mistake a session exit for a canceled turn.
public sealed class SessionInterruptedException : Exception
{
    public SessionInterruptedException()
        : base("The session was interrupted by Ctrl+C on an empty line.")
    {
    }

    public SessionInterruptedException(string message)
        : base(message)
    {
    }

    public SessionInterruptedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
