using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>
/// The built-in tool set for a session.
/// </summary>
public static class BuiltInTools
{
    /// <param name="searchRanker">Ranks the <c>Search</c> shortlist; null keeps Grep order (the composition root supplies it).</param>
    public static IReadOnlyList<AITool> Create(string projectRoot, Settings settings, string? editFormat = null,
        ISearchRanker? searchRanker = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(settings);

        bool respectIgnore = settings.Search?.RespectIgnore ?? false;
        // One index so Search and Symbols share the stamp-keyed definition cache.
        var symbolIndex = new SymbolIndex();
        return
        [
            new BashTool(projectRoot, settings.Tools?.Bash?.Timeout).Create(),
            ReadTool.Create(),
            new GrepTool(projectRoot, respectIgnore).Create(),
            new GlobTool(projectRoot, respectIgnore).Create(),
            new SearchTool(projectRoot, respectIgnore, ranker: searchRanker, symbolIndex: symbolIndex).Create(),
            new SymbolsTool(projectRoot, symbolIndex).Create(),
            WriteTool.Create(),
            EditingTool(editFormat)
        ];
    }

    /// <summary>
    /// Resolves a profile's <c>editFormat</c> to its editing tool: <c>searchReplace</c> (or unset) → <c>Edit</c>.
    /// </summary>
    public static ToolFunction EditingTool(string? editFormat) => editFormat switch
    {
        null or EditFormats.SearchReplace => EditTool.Create(),
        _ => throw new ArgumentException($"Unsupported editFormat '{editFormat}'; must be '{EditFormats.SearchReplace}'", nameof(editFormat))
    };
}
