namespace CodeNinja.Exceptions;

/// <summary>
///     A prompt that cannot be read or written, or a prompt folder that cannot be locked; the message names the path and the
///     reason.
/// </summary>
public class PromptException : Exception
{
    public PromptException(string message) : base(message)
    {
    }

    public PromptException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}
