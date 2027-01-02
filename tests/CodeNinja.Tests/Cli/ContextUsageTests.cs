using CodeNinja.Cli;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

/// <summary>The <c>/context</c> history estimate rejects non-JSON CLR values instead of stringifying them.</summary>
public sealed class ContextUsageTests
{
    [Fact]
    public void SystemPrompt_CountsOnlyTheEffectiveText()
    {
        var parts = new PrefixParts("variant", "instructions", "map", "catalog", "type", "root") { SystemPromptOverride = "  literal\n" };
        Assert.Equal(ContextUsage.MeasureParts(new PrefixParts("  literal\n", ""), [], [], []), ContextUsage.MeasureParts(parts, [], [], []));
    }

    [Fact]
    public void History_ResultOrArgumentWithNoJsonForm_ThrowsNotSupportedException()
    {
        ChatMessage[] badCall =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "Read", new Dictionary<string, object?> { ["custom"] = new TestJson.Opaque() })])
        ];
        ChatMessage[] badResult =
        [
            new(ChatRole.Tool, [new FunctionResultContent("c1", new TestJson.Opaque())])
        ];

        Assert.Throws<NotSupportedException>(() => ContextUsage.MeasureParts(new PrefixParts("", ""), [], [], badCall));
        Assert.Throws<NotSupportedException>(() => ContextUsage.MeasureParts(new PrefixParts("", ""), [], [], badResult));
    }
}
