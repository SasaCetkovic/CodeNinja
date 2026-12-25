namespace CodeNinja.Providers;

public static class ContextOverflow
{
    // Providers use different wording for the same context limit in HTTP and stream errors.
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

    // A transient error like "too many tokens per minute" can match a phrase but indicate a rate limit.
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