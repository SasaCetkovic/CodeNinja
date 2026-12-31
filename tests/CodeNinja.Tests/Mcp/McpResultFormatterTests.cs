using System.Text.Json;
using CodeNinja.Mcp;
using ModelContextProtocol.Protocol;

namespace CodeNinja.Tests.Mcp;

public sealed class McpResultFormatterTests
{
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "error: ")]
    public void StructuredContent_OnlyOmitsAnExactDuplicateOfATextBlock(bool isError, string prefix)
    {
        var payload = "{\"data\":\"" + new string('x', 6_000) + "\"}";
        var result = new CallToolResult
        {
            Content = [new TextContentBlock { Text = payload }, new TextContentBlock { Text = "summary" }],
            StructuredContent = JsonElement.Parse(payload),
            IsError = isError
        };
        Assert.Equal(prefix + payload + "\nsummary", McpResultFormatter.Format(result));

        // Neither the same JSON with different whitespace nor a substring counts as an exact match.
        result.Content = [new TextContentBlock { Text = payload + " " }];
        Assert.Equal(prefix + payload + " \n" + payload, McpResultFormatter.Format(result));
        result.Content = [new TextContentBlock { Text = "summary" }];
        Assert.Equal(prefix + "summary\n" + payload, McpResultFormatter.Format(result));
    }
}
