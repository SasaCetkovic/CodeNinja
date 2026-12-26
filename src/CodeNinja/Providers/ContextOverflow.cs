namespace CodeNinja.Providers;

public static class ContextOverflow
{
    // Providers use different wording for the same context limit in HTTP and stream errors.
    private static readonly IReadOnlyList<string> _phrases =
    [
        "context_length_exceeded",
        "context_window_exceeded",
        "input_too_long",
        "prompt_too_long",
        "context length",
        "context window",
        "prompt is too long",
        "too many tokens",
        "token limit",
        "max_new_tokens"
    ];

    // Do not echo a rejected prompt in diagnostics or the recovery offer.
    internal static string? FailureMessage(Exception? error)
    {
        if (!IsContextTooLong(error))
        {
            return error?.Message;
        }

        const string reason = "maximum context length exceeded (context_length_exceeded).";
        return error is HttpRequestException { StatusCode: { } status }
            ? $"Provider returned HTTP {(int)status}: {reason}"
            : $"Provider rejected the prompt: {reason}";
    }

    // A transient error like "too many tokens per minute" can match a phrase but indicate a rate limit.
    public static bool IsContextTooLong(Exception? error)
    {
        for (var current = error; current != null; current = current.InnerException)
        {
            if (current is OperationCanceledException ||
                current is HttpRequestException { StatusCode: { } status } &&
                (ProtocolClientSupport.IsTransientStatusCode(status) || (int)status is 401 or 402 or 403))
            {
                return false;
            }

            // Stream errors have no HTTP status and may use the same token-limit language for quotas.
            if (current is HttpRequestException or TurnFailureException &&
                (current.Message.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase) ||
                 current.Message.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) ||
                 current.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
                 current.Message.Contains("tokens per minute", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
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