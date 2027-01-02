using System.Globalization;
using System.Text.Json;
using CodeNinja.Mcp;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public sealed record ContextPart(string Label, long Tokens);

// The parts are estimates, so their sum can differ from the provider's reported total.
public static class ContextUsage
{
    private const string _SystemPromptLabel = "system prompt";
    private const string _InstructionsLabel = "project instructions";
    private const string _CatalogLabel = "skill catalog";
    private const string _RepoMapLabel = "repo map";
    private const string _BuiltInToolsLabel = "built-in tools";
    private const string _HistoryLabel = "history";
    private const string _TotalLabel = "total";
    private const string _ProviderNote = "(provider-reported prompt tokens of the last request)";
    private const string _EstimateNote = "(estimate: no request has reported prompt tokens yet)";
    private const string _Footer = "~ marks CodeNinja's estimate: one token per four UTF-8 bytes, not the model's tokenizer.";

    private static string McpServerLabel(string server)
    {
        return $"MCP server '{DisplayText.Safe(server)}'";
    }

    public static IReadOnlyList<ContextPart> MeasureParts(PrefixParts prefix, IEnumerable<AITool> tools, IEnumerable<McpToolDescriptor> mcpTools, IEnumerable<ChatMessage> history)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(mcpTools);
        ArgumentNullException.ThrowIfNull(history);

        var toolList = tools.ToList();
        var toolsByName = new Dictionary<string, AITool>(StringComparer.Ordinal);
        foreach (var tool in toolList)
        {
            toolsByName.TryAdd(tool.Name, tool);
        }

        // The catalog is local. Only schemas in the active request count; exact lookup
        // results are regular history, not extra schemas on subsequent requests.
        var mcpList = mcpTools.Where(d => toolsByName.ContainsKey(d.Name)).ToList();
        var wrappers = toolList.Where(t => t is ToolFunction { Catalog: not null }).ToList();
        var mcpNames = new HashSet<string>(mcpList.Select(d => d.Name), StringComparer.Ordinal);
        mcpNames.UnionWith(wrappers.Select(t => t.Name));

        prefix = prefix.Effective();
        var parts = new List<ContextPart>
        {
            new(_SystemPromptLabel, TokenEstimator.Estimate(prefix.Variant) + TokenEstimator.Estimate(prefix.ProjectRoot) + TokenEstimator.Estimate(prefix.TypePrompt)),
            new(_InstructionsLabel, TokenEstimator.Estimate(prefix.Instructions)),
            new(_CatalogLabel, TokenEstimator.Estimate(prefix.Catalog)),
            new(_RepoMapLabel, TokenEstimator.Estimate(prefix.RepoMap)),
            new(_BuiltInToolsLabel, toolList.Where(t => !mcpNames.Contains(t.Name)).Sum(EstimateTool))
        };

        if (wrappers.Count > 0)
        {
            parts.Add(new ContextPart("MCP discovery", wrappers.Sum(EstimateTool)));
        }

        foreach (var server in mcpList.GroupBy(d => d.Server, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            parts.Add(new ContextPart(McpServerLabel(server.Key), server.Sum(d => EstimateTool(toolsByName[d.Name]))));
        }

        parts.Add(new ContextPart(_HistoryLabel, history.Sum(EstimateMessage)));

        return parts;
    }

    public static long Total(IEnumerable<ContextPart> parts)
    {
        return parts.Sum(p => p.Tokens);
    }

    // ChatCompletionsClient only sends AIFunction tools, so other tools cost no prompt tokens.
    private static long EstimateTool(AITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);

        return tool is AIFunction function
            ? TokenEstimator.Estimate(JsonSerializer.Serialize(
                new ToolEstimateDto(function.Name, function.Description, function.JsonSchema),
                CliJsonContext.Default.ToolEstimateDto))
            : 0;
    }

    // Count tool arguments and results in the form ChatCompletionsClient sends them.
    private static long EstimateMessage(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        long tokens = 0;
        foreach (var content in message.Contents)
        {
            tokens += content switch
            {
                TextContent text => TokenEstimator.Estimate(text.Text),
                TextReasoningContent reasoning => TokenEstimator.Estimate(reasoning.Text),
                FunctionCallContent call => TokenEstimator.Estimate(call.Name) + TokenEstimator.Estimate(ArgumentsJson(call)),
                FunctionResultContent result => TokenEstimator.Estimate(ResultText(result.Result)),
                _ => 0
            };
        }

        return tokens;
    }

    private static string ArgumentsJson(FunctionCallContent call)
    {
        if (call.Arguments != null)
        {
            return MeaiJson.ArgumentsToJsonString(call.Arguments);
        }

        return call.RawRepresentation is string raw && !string.IsNullOrWhiteSpace(raw) ? raw : "{}";
    }

    private static string ResultText(object? result)
    {
        return MeaiJson.ResultToString(result);
    }

    public static IReadOnlyList<string> FormatLines(string profileName, IReadOnlyList<ContextPart> parts, ContextFill fill)
    {
        ArgumentNullException.ThrowIfNull(profileName);
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(fill);

        var name = DisplayText.Safe(profileName);
        int? window = fill.Window is int w and > 0 ? w : null;
        var lines = new List<string>
        {
            window is int size
                ? $"Context window of profile '{name}': {Count(size)} tokens"
                : $"Profile '{name}' has no contextWindow, so shares are not shown."
        };

        var rows = parts.Select(p => (p.Label, Count: "~" + Count(p.Tokens), Share: Share(p.Tokens, window), Note: ""))
            .Append((Label: _TotalLabel, Count: (fill.Estimated ? "~" : "") + Count(fill.Tokens), Share: Share(fill.Tokens, window),
                Note: fill.Estimated ? _EstimateNote : _ProviderNote))
            .ToList();

        var labelWidth = rows.Max(r => DisplayWidth.Of(r.Label));
        var countWidth = rows.Max(r => DisplayWidth.Of(r.Count));
        var shareWidth = rows.Max(r => DisplayWidth.Of(r.Share));
        foreach (var row in rows)
        {
            var line = row.Label + Padding(row.Label, labelWidth) + "  " + Padding(row.Count, countWidth) + row.Count;
            if (window is not null)
            {
                line += "  " + Padding(row.Share, shareWidth) + row.Share;
            }

            if (row.Note.Length > 0)
            {
                line += "  " + row.Note;
            }

            lines.Add(line);
        }

        lines.Add(_Footer);
        return lines;
    }

    private static string Padding(string cell, int width)
    {
        return new string(' ', Math.Max(0, width - DisplayWidth.Of(cell)));
    }

    private static string Count(long tokens)
    {
        return tokens.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static string Share(long tokens, int? window)
    {
        return window is int size
            ? (decimal.Floor(Math.Max(0, tokens) * 1000m / size) / 10).ToString("0.0", CultureInfo.InvariantCulture) + "%"
            : "";
    }
}
