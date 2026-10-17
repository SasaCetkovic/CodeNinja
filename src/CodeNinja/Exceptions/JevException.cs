namespace CodeNinja.Exceptions;

/// <summary>
///     A failed Jev call. <see cref="StatusCode" /> is set for a non-2xx response and null for a malformed one.
///     Messages never carry the API key.
/// </summary>
public class JevException : Exception
{
    public JevException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int? StatusCode { get; }
}
