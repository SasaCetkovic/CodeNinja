using System.Net;
using CodeNinja.Exceptions;
using CodeNinja.Providers;

namespace CodeNinja.Tests.Providers;

/// <summary>FR28: <see cref="ContextOverflow.IsContextTooLong"/> recognizes a provider's too-long rejection.</summary>
public sealed class ContextOverflowTests
{
    [Theory]
    [InlineData("http", 400, "context_length_exceeded", true)]
    [InlineData("http", 400, "This model's maximum context length is 8192 tokens", true)]
    [InlineData("http", 400, "prompt is too long: 210000 tokens > 200000 maximum", true)]
    [InlineData("http", 400, "Too many tokens in the request", true)]
    [InlineData("http", 400, "max_new_tokens must be at least 1", true)]
    [InlineData("turn", null, "stream failed: INPUT EXCEEDS THE CONTEXT WINDOW", true)]
    [InlineData("turn", null, "context_window_exceeded", true)]
    [InlineData("turn", null, "prompt_too_long", true)]
    [InlineData("turn", null, "rate_limit_error: token limit reached", false)]
    [InlineData("turn", null, "Too many tokens per minute", false)]
    [InlineData("turn", null, "insufficient_quota: token limit reached", false)]
    [InlineData("http", 401, "Invalid key for selected context length", false)]
    [InlineData("http", 402, "Monthly token limit reached", false)]
    [InlineData("http", 403, "This plan does not include that context window", false)]
    [InlineData("inner", null, "Token limit reached", true)]
    // A transient status is a rate limit, whatever its text; so is any other error that is not a provider's.
    [InlineData("http", 429, "Too many tokens per minute; retry later", false)]
    [InlineData("http", 500, "context length", false)]
    [InlineData("http", 503, "token limit", false)]
    [InlineData("http", 400, "{\"error\":{\"message\":\"invalid tool schema\"}}", false)]
    [InlineData("other", null, "context length", false)]
    [InlineData("null", null, "", false)]
    public void IsContextTooLong_FindsATooLongPhrase_InAProviderRejectionOrAFailedStream(string kind, int? status, string text,
        bool expected)
    {
        Exception? error = kind switch
        {
            "http" => new HttpRequestException($"Provider returned HTTP {status}: {text}", null, (HttpStatusCode)status!.Value),
            "turn" => new TurnFailureException(text),
            "inner" => new InvalidOperationException("wrapped",
                new AggregateException(new HttpRequestException($"Provider returned HTTP 400 (Bad Request): {text}"))),
            "other" => new InvalidOperationException(text),
            _ => null
        };

        Assert.Equal(expected, ContextOverflow.IsContextTooLong(error));
    }
}
