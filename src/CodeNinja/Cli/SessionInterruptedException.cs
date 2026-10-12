namespace CodeNinja.Cli;

/// <summary>
///     Ctrl+C pressed on an empty line at a prompt the line editor reads (the input prompt, the plan offer or the handoff
///     offer): the user ends the session. <see cref="ConsoleTerminal.ReadLine" /> throws it, and it unwinds the REPL through
///     its <c>await using</c>, so the session is disposed (background work cancelled, session file released, owned MCP
///     connections closed) before the process exits with code 1. It is deliberately not an
///     <see cref="OperationCanceledException" />, so no turn or handoff catch mistakes it for a cancelled turn.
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
