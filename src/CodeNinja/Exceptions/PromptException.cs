namespace CodeNinja.Exceptions;

public class PromptException : Exception
{
    public PromptException(string message) : base(message)
    {
    }

    public PromptException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}
