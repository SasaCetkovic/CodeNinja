using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Mcp;
using CodeNinja.Session;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     One part of the model's context and its estimated tokens, as <c>/context</c> lists it.
/// </summary>
public sealed record ContextPart(string Label, long Tokens);

/// <summary>
///     Measures what fills the model's context and formats the <c>/context</c> listing. Every part is CodeNinja's
///     estimate (<see cref="TokenEstimator" />, one token per four UTF-8 bytes, not the model's tokenizer); the total is the
///     provider-reported prompt tokens of the last request when there are any. Display-only: nothing here reaches a
///     request, the transcript, the session file or a diagnostics record.
/// </summary>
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

    // The options the protocol clients write tool results and arguments with (ProtocolClientSupport), so a tool or an
    // argument object estimates the same compact JSON that is sent.
    private static readonly JsonSerializerOptions _wireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        TypeInfoResolver = CommonJsonContext.Default
    };

    /// <summary>The <c>/context</c> label of an MCP server's row; the name is shown through <c>DisplayText.Safe</c>.</summary>
    private static string McpServerLabel(string server)
    {
        return $"MCP server '{DisplayText.Safe(server)}'";
    }

    /// <summary>
    ///     The parts, in <c>/context</c> order: the system prompt (prompt variant, project-root line and agent-type prompt),
    ///     project instructions, the skill catalog, the repo map, built-in tools (every tool in <paramref name="tools" /> that
    ///     is not an MCP tool), one row per MCP server with a tool in <paramref name="mcpTools" /> (by server name, ordinal)
    ///     and the history. The blank lines that join the system message's parts are not counted.
    /// </summary>
    public static IReadOnlyList<ContextPart> MeasureParts(PrefixParts prefix, IEnumerable<AITool> tools, IEnumerable<McpToolDescriptor> mcpTools, IEnumerable<ChatMessage> history)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(mcpTools);
        ArgumentNullException.ThrowIfNull(history);

        var toolList = tools.ToList();
        var mcpList = mcpTools.ToList();
        var mcpNames = new HashSet<string>(mcpList.Select(d => d.Name), StringComparer.Ordinal);
        var toolsByName = new Dictionary<string, AITool>(StringComparer.Ordinal);
        foreach (var tool in toolList)
        {
            toolsByName.TryAdd(tool.Name, tool);
        }

        var parts = new List<ContextPart>
        {
            new(_SystemPromptLabel, TokenEstimator.Estimate(prefix.Variant) + TokenEstimator.Estimate(prefix.ProjectRoot) + TokenEstimator.Estimate(prefix.TypePrompt)),
            new(_InstructionsLabel, TokenEstimator.Estimate(prefix.Instructions)),
            new(_CatalogLabel, TokenEstimator.Estimate(prefix.Catalog)),
            new(_RepoMapLabel, TokenEstimator.Estimate(prefix.RepoMap)),
            new(_BuiltInToolsLabel, toolList.Where(t => !mcpNames.Contains(t.Name)).Sum(EstimateTool))
        };

        foreach (var server in mcpList.GroupBy(d => d.Server, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            parts.Add(new ContextPart(
                McpServerLabel(server.Key),
                server.Sum(d => toolsByName.TryGetValue(d.Name, out var tool) ? EstimateTool(tool) : 0)));
        }

        parts.Add(new ContextPart(_HistoryLabel, history.Sum(EstimateMessage)));

        return parts;
    }

    /// <summary>The sum of <paramref name="parts" />: the estimated total.</summary>
    public static long Total(IEnumerable<ContextPart> parts)
    {
        return parts.Sum(p => p.Tokens);
    }

    /// <summary>
    ///     A tool's estimate: the compact JSON <c>{"name","description","parameters"}</c>, the <c>function</c> object
    ///     <c>ChatCompletionsClient</c> sends. A tool that is not an <see cref="AIFunction" /> is not sent, so it counts 0.
    /// </summary>
    private static long EstimateTool(AITool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);

        return tool is AIFunction function
            ? TokenEstimator.Estimate(new JsonObject
            {
                ["name"] = function.Name,
                ["description"] = function.Description,
                ["parameters"] = JsonFreeForm.ToNode(function.JsonSchema)
            }.ToJsonString(_wireJsonOptions))
            : 0;
    }

    /// <summary>
    ///     A history message's estimate: its text, its reasoning text, each tool call's name plus its compact-JSON
    ///     arguments, and each tool result's text. A string result counts as itself, a JSON string as its value and any
    ///     other result as compact JSON, as <c>ChatCompletionsClient</c> sends them.
    /// </summary>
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
            return SerializeOrText(call.Arguments);
        }

        return call.RawRepresentation is string raw && !string.IsNullOrWhiteSpace(raw) ? raw : "{}";
    }

    private static string ResultText(object? result)
    {
        return result switch
        {
            null => string.Empty,
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() ?? string.Empty,
            _ => SerializeOrText(result)
        };
    }

    // The display never fails on a value the serializer cannot write; it counts the value's text instead.
    private static string SerializeOrText(object value)
    {
        try
        {
            return JsonFreeForm.ToJsonString(value, _wireJsonOptions, unknownAsText: true);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            return value.ToString() ?? string.Empty;
        }
    }

    /// <summary>
    ///     The <c>/context</c> lines: a header naming the profile and its window (or that it has none), one row per part
    ///     (label, <c>~</c> count and, with a window, the share), the total row with its source, and the footer explaining
    ///     <c>~</c>. Counts are invariant <c>N0</c>; shares have one decimal, rounded down like the meter's percent.
    ///     Columns are aligned by display width (<see cref="DisplayWidth" />), separated by two spaces.
    /// </summary>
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

    // The spaces that bring a cell to the column's width in terminal columns (DisplayWidth), never negative.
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
