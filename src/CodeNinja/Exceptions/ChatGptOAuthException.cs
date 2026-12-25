namespace CodeNinja.Exceptions;

// Login prints the message verbatim. Keep tokens and raw response bodies out of it.
public class ChatGptOAuthException : Exception
{
    public ChatGptOAuthException(
        string message,
        int? statusCode = null,
        string? errorCode = null,
        bool isPermanent = false,
        Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        IsPermanent = isPermanent;
    }

    public int? StatusCode { get; }

    public string? ErrorCode { get; }

    public bool IsPermanent { get; }
}
