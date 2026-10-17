using CodeNinja.Exceptions;

namespace CodeNinja.Providers;

/// <summary>
///     Recognizes a provider's rejection of a request whose context is too long for the model. Providers
///     word it differently, so the check looks for known phrases in the error text: <see cref="ProtocolClientSupport" />
///     puts the response body into the <see cref="HttpRequestException" /> message, and the protocol clients raise a
///     <see cref="TurnFailureException" /> for a stream that fails.
/// </summary>
public static class ContextOverflow
{
    /// <summary>The phrases, matched ignoring case, that mark a too-long rejection.</summary>
    private static readonly IReadOnlyList<string> _phrases =
    [
        "context_length_exceeded",
        "context length",
        "context window",
        "prompt is too long",
        "too many tokens",
        "token limit",
        "max_new_tokens"
    ];

    /// <summary>
    ///     Whether <paramref name="error" /> or one of its inner exceptions is an <see cref="HttpRequestException" /> or a
    ///     <see cref="TurnFailureException" /> whose message contains one of <see cref="_phrases" />, ignoring case. An
    ///     <see cref="HttpRequestException" /> with a transient status (<see cref="ProtocolClientSupport.IsTransientStatusCode" />)
    ///     never counts: a rate limit such as "too many tokens per minute" is not a context too long.
    /// </summary>
    public static bool IsContextTooLong(Exception? error)
    {
        for (var current = error; current != null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } status } && ProtocolClientSupport.IsTransientStatusCode(status))
            {
                continue;
            }

            if (current is HttpRequestException or TurnFailureException &&
                _phrases.Any(phrase => current.Message.Contains(phrase, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }
}