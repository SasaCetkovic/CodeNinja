using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Search;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tools;

/// <summary>Unified text and symbol search, with ranking encapsulated by the search engine.</summary>
public sealed class SearchTool
{
    public const string Name = "Search";

    private const string _Description =
        "Searches file contents and symbol definitions with a case-sensitive regular expression. " +
        "Escape regex metacharacters for literal matching. Returns at most 255 deduplicated entries " +
        "with absolute paths and one-based line numbers, in path and line order by default. " +
        "Text includes gitignored files unless respectIgnore is true; symbol discovery always honors repository ignore rules. " +
        "Sensitive files such as .env files and private keys are left out; the result says how many matches were withheld.";

    private const string _Schema = """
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

    /// <param name="sensitiveFiles">
    ///     The sensitive-file denylist for the engine this tool creates; null applies the
    ///     defaults with this project root. Ignored when <paramref name="engine" /> is given.
    /// </param>
    public SearchTool(
        string projectRoot,
        bool respectIgnoreDefault = false,
        SearchEngine? engine = null,
        ISearchRanker? ranker = null,
        SymbolIndex? symbolIndex = null,
        SensitiveFiles? sensitiveFiles = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _respectIgnoreDefault = respectIgnoreDefault;
        _engine = engine ?? new SearchEngine(projectRoot, ranker, symbolIndex, respectIgnoreDefault, sensitiveFiles);
    }

    public ToolFunction Create()
    {
        return new ToolFunction(Name, _Description, _Schema, ToolAccess.Read, ExecuteAsync);
    }

    private async Task<string> ExecuteAsync(AIFunctionArguments args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var query = ToolArgs.GetString(args, "query");

        if (string.IsNullOrWhiteSpace(query))
        {
            return "error: query must not be blank";
        }

        try
        {
            var ranking = await _engine.SearchAsync(
                query,
                ToolArgs.GetString(args, "path"),
                ToolArgs.GetBool(args, "respectIgnore") ?? _respectIgnoreDefault,
                cancellationToken);

            // The withheld line comes first, before "no relevant hits" and before "No matches found".
            var notice = ranking?.Withheld is > 0 ? SensitiveFiles.WithheldNotice(ranking.Withheld) + "\n" : string.Empty;

            if (ranking?.Hits is not { Count: > 0 } hits)
            {
                return notice + "No matches found";
            }

            var limit = ToolArgs.GetInt(args, "head_limit");
            var selected = limit is > 0 ? hits.Take(limit.Value) : hits;
            var output = string.Join('\n', selected);

            return notice + (ranking.NoRelevantHits ? "no relevant hits\n" + output : output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"error: {ex.Message}";
        }
    }
}
