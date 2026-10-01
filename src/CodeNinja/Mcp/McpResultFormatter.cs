using System.Text.Encodings.Web;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace CodeNinja.Mcp;

/// <summary>Converts protocol content into ordinary tool output without forwarding binary payloads.</summary>
internal static class McpResultFormatter
{
    // Output is model-facing text, not HTML: keep non-ASCII and markup characters readable.
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Format(CallToolResult result)
    {
        if (result.Content is null && result.StructuredContent is null) return "error: invalid MCP result";
        var parts = new List<string>();
        foreach (var block in result.Content ?? [])
        {
            parts.Add(block switch
            {
                TextContentBlock text => text.Text,
                ImageContentBlock => "[image omitted]",
                AudioContentBlock => "[audio omitted]",
                EmbeddedResourceBlock { Resource: TextResourceContents text } => $"{text.Uri}\n{text.Text}",
                EmbeddedResourceBlock { Resource: BlobResourceContents } => "[binary resource omitted]",
                ResourceLinkBlock link => string.Join('\n', new[] { string.IsNullOrEmpty(link.Title) ? link.Name : link.Title, link.Uri, link.Description }
                    .Where(value => !string.IsNullOrEmpty(value))),
                _ => "[unsupported content omitted]"
            });
        }
        if (result.StructuredContent is { } structured) parts.Add(JsonSerializer.Serialize(structured, Json));
        string output = string.Join('\n', parts);
        return result.IsError == true ? (output.Length == 0 ? "error:" : "error: " + output) : output;
    }
}
