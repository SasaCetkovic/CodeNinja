namespace CodeNinja.Exceptions;

/// <summary>
///     Ctrl+C pressed on an empty line at a prompt the line editor reads (the input prompt, the plan offer or the handoff offer): the user ends the session.
///     It is deliberately not an <see cref="OperationCanceledException" />, so no turn or handoff catch mistakes it for a canceled turn.
/// </summary>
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
