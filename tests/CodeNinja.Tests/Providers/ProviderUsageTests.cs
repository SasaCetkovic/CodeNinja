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

    [Theory]
    [InlineData("event: error\n", "error")]
    [InlineData("", "error")]
    [InlineData("", "ok")]
    public async Task ChatUsage_MergesCumulativeFieldsEvenOnAnError(string eventHeader, string outcome)
    {
        var payload = outcome == "ok" ? "\"choices\":[]" : "\"error\":{\"message\":\"failed\"}";
        var sse = $$$"""
            data: {"choices":[],"usage":{"prompt_tokens":1000,"prompt_tokens_details":{"cached_tokens":800,"cache_write_tokens":100},"completion_tokens":1}}

            {{{eventHeader}}}data: { {{{payload}}},"usage":{"completion_tokens":100,"completion_tokens_details":{"reasoning_tokens":25},"cost_usd":0.002}}

            data: [DONE]
            """ + "\n\n";
        using var handler = ResponsesHandler.Streams(sse);
        using var http = new HttpClient(handler);
        var calls = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(new ChatCompletionsClient(http, Priced),
            NullLogger<ProviderDiagnosticsChatClient>.Instance, calls.Add);
        var response = client.GetResponseAsync([new ChatMessage(ChatRole.User, "fixture")]);
        if (outcome == "error")
        {
            var failure = await Assert.ThrowsAsync<TurnFailureException>(() => response);
            Assert.Contains("failed", failure.Message);
        }
        else
        {
            var usage = (await response).Usage;
            Assert.Equal(1000, usage?.InputTokenCount);
            Assert.Equal(100, usage?.OutputTokenCount);
        }

        var call = Assert.Single(calls);
        Assert.Equal(outcome, call.Outcome);
        Assert.Equal(1000, call.InputTokens);
        Assert.Equal(800, call.CachedInputTokens);
        Assert.Equal(100, call.CacheWriteTokens);
        Assert.Equal(100, call.OutputTokens);
        Assert.Equal(25, call.ReasoningTokens);
        Assert.Equal(0.002m, call.ReportedCostUsd);
    }

    [Theory]
    [InlineData("response.completed")]
    [InlineData("response.failed")]
    [InlineData("error")]
    public async Task ResponsesUsage_MergesCumulativeFieldsEvenOnAnError(string terminal)
    {
        const string lastUsage = """{"output_tokens":100,"input_tokens_details":{"cache_write_tokens":100}}""";
        var last = terminal switch
        {
            "response.completed" => ResponsesFixtures.Completed(lastUsage),
            "response.failed" => """{"type":"response.failed","response":{"error":{"message":"failed"},"usage":""" + lastUsage + "}}",
            _ => """{"type":"error","message":"failed","usage":""" + lastUsage + "}"
        };
        var sse = ResponsesFixtures.Events(
            """{"type":"response.created","response":{"usage":{"input_tokens":1000,"input_tokens_details":{"cached_tokens":800}}}}""",
            """{"type":"response.in_progress","response":{"usage":{"output_tokens":50,"output_tokens_details":{"reasoning_tokens":25}}}}""",
            last);
        using var handler = ResponsesHandler.Streams(sse);
        using var http = new HttpClient(handler);
        var calls = new List<ProviderCallRecord>();
        var profile = Priced with { Protocol = "responses" };
        using var client = new ProviderDiagnosticsChatClient(new ResponsesClient(http, profile), NullLogger<ProviderDiagnosticsChatClient>.Instance, calls.Add);
        var response = client.GetResponseAsync([new ChatMessage(ChatRole.User, "fixture")]);
        if (terminal == "response.completed")
        {
            var usage = (await response).Usage;
            Assert.Equal(1000, usage?.InputTokenCount);
            Assert.Equal(100, usage?.OutputTokenCount);
        }
        else
        {
            await Assert.ThrowsAsync<TurnFailureException>(() => response);
        }

        var call = Assert.Single(calls);
        Assert.Equal(terminal == "response.completed" ? "ok" : "error", call.Outcome);
        Assert.Equal(1000, call.InputTokens);
        Assert.Equal(800, call.CachedInputTokens);
        Assert.Equal(100, call.CacheWriteTokens);
        Assert.Equal(100, call.OutputTokens);
        Assert.Equal(25, call.ReasoningTokens);
        Assert.Equal(0.0019m, new UsageLedger("s").Record(profile, call).CostUsd);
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
        Assert.Null(call.CachedInputTokens);
        Assert.Null(call.CacheWriteTokens);
        Assert.Equal(0.002m, call.ReportedCostUsd);
        // Missing cache categories cannot be priced at the profile's distinct read/write rates.
        Assert.Null(new UsageLedger("s").Record(profile, call with { ReportedCostUsd = null }).CostUsd);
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
