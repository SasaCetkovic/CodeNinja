using CodeNinja.CodeIntel;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>Unified text and symbol search, with ranking encapsulated by the search engine.</summary>
public sealed class SearchTool
{
    public const string Name = "Search";
    private const string Description =
        "Searches file contents and symbol definitions with a case-sensitive regular expression. " +
        "Escape regex metacharacters for literal matching. Returns at most 255 deduplicated entries " +
        "with absolute paths and one-based line numbers, in path and line order by default. " +
        "Text includes gitignored files unless respectIgnore is true; symbol discovery always honors repository ignore rules.";

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "description": "Case-sensitive regular expression for text and symbol names. Escape metacharacters for literal matching." },
            "path": { "type": "string", "description": "File or directory to search (absolute, or relative to the project root). Defaults to the project root." },
            "head_limit": { "type": "integer", "minimum": 1, "description": "Limit output entries further; the shortlist always contains at most 255 entries." },
            "respectIgnore": { "type": "boolean", "description": "When true, text search honors repository ignore files. Defaults to the project setting (false). Symbol discovery always honors repository ignore rules." }
          },
          "required": ["query"],
          "additionalProperties": false
        }
        """;

    private readonly SearchEngine _engine;
    private readonly bool _respectIgnoreDefault;

    public SearchTool(string projectRoot, bool respectIgnoreDefault = false, SearchEngine? engine = null,
        ISearchRanker? ranker = null, SymbolIndex? symbolIndex = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _respectIgnoreDefault = respectIgnoreDefault;
        _engine = engine ?? new SearchEngine(projectRoot, ranker, symbolIndex, respectIgnoreDefault);
    }

    public ToolFunction Create() => new(Name, Description, Schema, "read", ExecuteAsync);

    public async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? query = ToolArgs.GetString(args, "query");
        if (string.IsNullOrWhiteSpace(query)) return "error: query must not be blank";
        try
        {
            var ranking = await _engine.SearchAsync(query, ToolArgs.GetString(args, "path"),
                ToolArgs.GetBool(args, "respectIgnore") ?? _respectIgnoreDefault, cancellationToken).ConfigureAwait(false);
            if (ranking?.Hits is not { Count: > 0 } hits) return "No matches found";
            int? limit = ToolArgs.GetInt(args, "head_limit");
            var selected = limit is > 0 ? hits.Take(limit.Value) : hits;
            string output = string.Join('\n', selected);
            return ranking.NoRelevantHits ? "no relevant hits\n" + output : output;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"error: {ex.Message}";
        }
    }
}
