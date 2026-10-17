using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Utilities;
using ModelContextProtocol.Protocol;

namespace CodeNinja.Mcp;

/// <summary>Converts protocol content into ordinary tool output without forwarding binary payloads.</summary>
internal static class McpResultFormatter
{
    public static string Format(CallToolResult result)
    {
        if (result.Content is null && result.StructuredContent is null)
        {
            return "error: invalid MCP result";
        }

        var parts = new List<string>();
        foreach (var block in result.Content ?? [])
        {
            parts.Add(Text(block));
        }

        if (result.StructuredContent is { } structured)
        {
            parts.Add(JsonSerializer.Serialize(structured, JsonText.Relaxed.TypeInfo<JsonElement>()));
        }

        var output = string.Join('\n', parts);

        if (result.IsError != true)
        {
            return output;
        }

        return output.Length == 0 ? "error:" : "error: " + output;
    }

    private static string Text(ContentBlock block)
    {
        return block switch
        {
            TextContentBlock text => text.Text,
            ImageContentBlock => "[image omitted]",
            AudioContentBlock => "[audio omitted]",
            EmbeddedResourceBlock { Resource: TextResourceContents text } => $"{text.Uri}\n{text.Text}",
            EmbeddedResourceBlock { Resource: BlobResourceContents } => "[binary resource omitted]",
            ResourceLinkBlock link => LinkText(link),
            _ => "[unsupported content omitted]"
        };
    }

    /// <summary>A resource link's title (or name), URI and description, one per line, skipping empty ones.</summary>
    private static string LinkText(ResourceLinkBlock link)
    {
        var lines = new[] { string.IsNullOrEmpty(link.Title) ? link.Name : link.Title, link.Uri, link.Description };

        return string.Join('\n', lines.Where(value => !string.IsNullOrEmpty(value)));
    }
}