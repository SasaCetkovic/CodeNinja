using CodeNinja.Providers;

namespace CodeNinja.Tests.Providers;

/// <summary>FR28: <see cref="ContextOverflow.IsContextTooLong"/> recognizes a provider's too-long rejection.</summary>
public sealed class ContextOverflowTests
{
    [Theory]
    [InlineData("context_length_exceeded")]
    [InlineData("This model's maximum context length is 8192 tokens")]
    [InlineData("input exceeds the context window")]
    [InlineData("prompt is too long: 210000 tokens > 200000 maximum")]
    [InlineData("Too many tokens in the request")]
    [InlineData("Token limit reached")]
    [InlineData("max_new_tokens must be at least 1")]
    [InlineData("CONTEXT LENGTH")]
    public void EachPhrase_InAnHttpError_IsTooLong(string body)
    {
        Assert.True(ContextOverflow.IsContextTooLong(new HttpRequestException($"Provider returned HTTP 400 (Bad Request): {body}")));
    }

    [Fact]
    public void EveryListedPhrase_Matches()
    {
        Assert.All(ContextOverflow.Phrases, phrase =>
            Assert.True(ContextOverflow.IsContextTooLong(new TurnFailureException($"stream failed: {phrase.ToUpperInvariant()}"))));
    }

    [Fact]
    public void AnInnerException_IsFound()
    {
        var error = new InvalidOperationException("wrapped",
            new AggregateException(new HttpRequestException("Provider returned HTTP 400 (Bad Request): context_length_exceeded")));

        Assert.True(ContextOverflow.IsContextTooLong(error));
    }

    [Theory]
    [InlineData(429, "Too many tokens per minute; retry later")]
    [InlineData(429, "token limit reached for this minute")]
    [InlineData(500, "context length")]
    [InlineData(503, "too many tokens")]
    [InlineData(504, "token limit")]
    public void ATransientStatus_WithAMatchingPhrase_IsNot(int status, string body)
    {
        Assert.False(ContextOverflow.IsContextTooLong(new HttpRequestException(
            $"Provider returned HTTP {status}: {body}", null, (System.Net.HttpStatusCode)status)));
        Assert.True(ContextOverflow.IsContextTooLong(new HttpRequestException(
            $"Provider returned HTTP 400 (Bad Request): {body}", null, System.Net.HttpStatusCode.BadRequest)));
    }

    [Fact]
    public void ANonMatching400_OtherExceptionTypes_AndNull_AreNot()
    {
        Assert.False(ContextOverflow.IsContextTooLong(
            new HttpRequestException("Provider returned HTTP 400 (Bad Request): {\"error\":{\"message\":\"invalid tool schema\"}}")));
        Assert.False(ContextOverflow.IsContextTooLong(new InvalidOperationException("context length")));
        Assert.False(ContextOverflow.IsContextTooLong(null));
    }
}
