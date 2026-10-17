using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>The <c>/context</c> history estimate of values the serializer has no metadata for.</summary>
public sealed class ContextUsageTests
{
    [Fact]
    public void History_ResultAndArgumentOfATypeWithNoMetadata_CountTheirTextInTheirPlace()
    {
        using var fallback = TestJson.ExpectTextFallback();
        ChatMessage[] history =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "Read", new Dictionary<string, object?> { ["custom"] = new TestJson.Opaque() })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", new TestJson.Opaque())])
        ];

        var parts = ContextUsage.MeasureParts(new PrefixParts("", ""), [], [], history);

        long expected = TokenEstimator.Estimate("Read") + TokenEstimator.Estimate("""{"custom":"opaque value"}""")
                        + TokenEstimator.Estimate("\"opaque value\"");
        Assert.Equal(expected, parts[^1].Tokens);
    }
}
