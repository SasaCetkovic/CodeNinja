using CodeNinja.Utilities;

namespace CodeNinja.Exceptions;

/// <summary>
///     A failed OAuth request. The message names the request, the HTTP status and the server's <c>error</c> and
///     <c>error_description</c> fields (each labeled with <see cref="DisplayText.Safe" />), never a raw body or a token.
///     <see cref="IsPermanent" /> marks a refresh failure that a retry cannot fix.
/// </summary>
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

    /// <summary>The HTTP status, or null when no response arrived.</summary>
    public int? StatusCode { get; }

    /// <summary>The error code read from <c>error</c>, <c>error.code</c> or a top-level <c>code</c>, or null.</summary>
    public string? ErrorCode { get; }

    public bool IsPermanent { get; }
}
