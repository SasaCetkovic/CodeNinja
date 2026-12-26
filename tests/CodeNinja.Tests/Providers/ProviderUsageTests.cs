using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Providers;

public sealed class ProviderUsageTests
{
    private static readonly Profile Priced = new("p", Provider: "api", Model: "m", ApiKey: "fixture", Endpoint: "https://invalid.example/v1",
        Pricing: new ApiPricing(2, 2, 10, 0.5m, 3));

    [Theory]
    [InlineData("chat-completions")]
    [InlineData("responses")]
    [InlineData("anthropic")]
    public async Task Protocols_NormalizeCacheSubsetsAndTakeTheLastCumulativeUsage(string protocol)
    {
        var profile = Priced with { Protocol = protocol };
        var stream = protocol switch
        {
            "anthropic" => AnthropicFixtures.Events(
                """{"type":"message_start","message":{"usage":{"input_tokens":100,"cache_creation_input_tokens":100,"cache_read_input_tokens":800,"output_tokens":1}}}""",
                """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":100,"output_tokens_details":{"thinking_tokens":25}}}""",
                """{"type":"message_stop"}"""),
            "responses" => ResponsesFixtures.Events(ResponsesFixtures.Completed(
                """{"input_tokens":1000,"output_tokens":100,"input_tokens_details":{"cached_tokens":800,"cache_write_tokens":100},"output_tokens_details":{"reasoning_tokens":25}}""")),
            _ => """
                data: {"choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":100,"prompt_tokens_details":{"cached_tokens":800,"cache_write_tokens":100},"completion_tokens_details":{"reasoning_tokens":25}}}

                data: [DONE]
                """ + "\n\n"
        };
        using var handler = ResponsesHandler.Streams(stream);
        using var http = new HttpClient(handler);
        var calls = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(protocol switch
        {
            "anthropic" => new AnthropicMessagesClient(http, profile),
            "responses" => new ResponsesClient(http, profile),
            _ => new ChatCompletionsClient(http, profile)
        }, NullLogger<ProviderDiagnosticsChatClient>.Instance, calls.Add);
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "fixture")]);
        var call = Assert.Single(calls);
        Assert.Equal(1000, call.InputTokens);
        Assert.Equal(800, call.CachedInputTokens);
        Assert.Equal(100, call.CacheWriteTokens);
        Assert.Equal(100, call.OutputTokens);
        Assert.Equal(25, call.ReasoningTokens);
        Assert.Equal(0.0019m, new UsageLedger("s").Record(profile, call).CostUsd);
        Assert.DoesNotContain("pricing", Assert.Single(handler.Requests).Body);
    }

    [Fact]
    public async Task FailedResponsesEventRetainsExplicitUsdAndUsageWithoutCommittingAResponse()
    {
        var sse = ResponsesFixtures.Events(ResponsesFixtures.Created,
            """{"type":"response.failed","response":{"error":{"message":"failed"},"usage":{"input_tokens":122,"output_tokens":88,"cost_usd":0.00247}}}""");
        using var handler = ResponsesHandler.Streams(sse);
        using var http = new HttpClient(handler);
        var calls = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(new ResponsesClient(http, Priced with { Protocol = "responses" }),
            NullLogger<ProviderDiagnosticsChatClient>.Instance, calls.Add);
        await Assert.ThrowsAsync<TurnFailureException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "fixture")]));
        var call = Assert.Single(calls);
        Assert.Equal("error", call.Outcome);
        Assert.Equal(122, call.InputTokens);
        Assert.Equal(88, call.OutputTokens);
        Assert.Equal(0.00247m, call.ReportedCostUsd);
        Assert.Equal(0.00247m, new UsageLedger("s").Record(Priced, call).CostUsd);
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("responses")]
    public async Task ErrorEventKeepsItsOwnReportedUsage(string protocol)
    {
        const string failure = """{"type":"error","error":{"type":"invalid_request_error","message":"failed"},"usage":{"input_tokens":50,"output_tokens":2,"cost_usd":0.002}}""";
        var sse = protocol == "anthropic" ? AnthropicFixtures.Events(failure) : ResponsesFixtures.Events(failure);
        using var handler = ResponsesHandler.Streams(sse);
        using var http = new HttpClient(handler);
        var calls = new List<ProviderCallRecord>();
        var profile = Priced with { Protocol = protocol };
        using var client = new ProviderDiagnosticsChatClient(protocol == "anthropic"
            ? new AnthropicMessagesClient(http, profile) : new ResponsesClient(http, profile),
            NullLogger<ProviderDiagnosticsChatClient>.Instance, calls.Add);
        await Assert.ThrowsAsync<TurnFailureException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "fixture")]));
        var call = Assert.Single(calls);
        Assert.Equal("error", call.Outcome);
        Assert.Equal(50, call.InputTokens);
        Assert.Equal(2, call.OutputTokens);
        Assert.Equal(0.002m, call.ReportedCostUsd);
    }

    [Fact]
    public async Task InterruptedAnthropicStreamRetainsReportedUsageWithoutFabricatingInputOrCost()
    {
        var sse = AnthropicFixtures.Events("""{"type":"message_start","message":{"usage":{"cache_read_input_tokens":11,"output_tokens":1,"cost":42}}}""");
        using var handler = ResponsesHandler.Streams(sse);
        using var http = new HttpClient(handler);
        var calls = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(new AnthropicMessagesClient(http, Priced with { Protocol = "anthropic" }),
            NullLogger<ProviderDiagnosticsChatClient>.Instance, calls.Add);
        await Assert.ThrowsAsync<TurnFailureException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "fixture")]));
        var call = Assert.Single(calls);
        Assert.Equal("error", call.Outcome);
        Assert.Null(call.InputTokens);
        Assert.Equal(11, call.CachedInputTokens);
        Assert.Null(call.ReportedCostUsd);
    }
}
