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
    /// <param name="symbolIndex">The index Search and Symbols share; null creates one (the composition root may pass its own
    /// to share it with further Search instances).</param>
    public static IReadOnlyList<AITool> Create(string projectRoot, Settings settings, string? editFormat = null,
        ISearchRanker? searchRanker = null, SymbolIndex? symbolIndex = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(settings);

        bool respectIgnore = settings.Search?.RespectIgnore ?? false;
        // One denylist (defaults plus search.sensitiveFiles) for Grep, Glob and Search.
        var sensitiveFiles = SensitiveFiles.FromSettings(projectRoot, settings);
        // One index so Search and Symbols share the stamp-keyed definition cache.
        symbolIndex ??= new SymbolIndex();
        return
        [
            new BashTool(projectRoot, settings.Tools?.Bash?.Timeout).Create(),
            ReadTool.Create(),
            new GrepTool(projectRoot, respectIgnore, sensitiveFiles).Create(),
            new GlobTool(projectRoot, respectIgnore, sensitiveFiles).Create(),
            CreateSearch(projectRoot, settings, searchRanker, symbolIndex, sensitiveFiles),
            new SymbolsTool(projectRoot, symbolIndex).Create(),
            WriteTool.Create(),
            EditingTool(editFormat),
            DeleteTool.Create()
        ];
    }

    /// <summary>
    /// The session's <c>Search</c> tool; child sessions build theirs here too, so both stay configured alike. Without
    /// <paramref name="sensitiveFiles"/>, the denylist is built from <paramref name="projectRoot"/> and
    /// <c>search.sensitiveFiles</c>.
    /// </summary>
    internal static ToolFunction CreateSearch(string projectRoot, Settings settings, ISearchRanker? ranker, SymbolIndex symbolIndex,
        SensitiveFiles? sensitiveFiles = null) =>
        new SearchTool(projectRoot, settings.Search?.RespectIgnore ?? false, ranker: ranker, symbolIndex: symbolIndex,
            sensitiveFiles: sensitiveFiles ?? SensitiveFiles.FromSettings(projectRoot, settings)).Create();

    /// <summary>
    /// Resolves a profile's <c>editFormat</c> to its editing tool: <c>searchReplace</c> (or unset) → <c>Edit</c>.
    /// </summary>
    public static ToolFunction EditingTool(string? editFormat) => editFormat switch
    {
        null or EditFormats.SearchReplace => EditTool.Create(),
        _ => throw new ArgumentException($"Unsupported editFormat '{editFormat}'; must be '{EditFormats.SearchReplace}'", nameof(editFormat))
    };
}
