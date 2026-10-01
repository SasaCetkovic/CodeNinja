namespace CodeNinja.Search;

/// <summary>
/// Result of ranking search candidates.
/// </summary>
public sealed record SearchRankingResult(
    IReadOnlyList<SearchHit> Hits,
    bool NoRelevantHits = false);

/// <summary>
/// Ranking seam for search candidate results (FR10).
/// </summary>
public interface ISearchRanker
{
    /// <summary>
    /// Ranks candidate hits for the given query.
    /// </summary>
    Task<SearchRankingResult> RankAsync(
        string query,
        IReadOnlyList<SearchHit> candidates,
        CancellationToken cancellationToken);
}

/// <summary>
/// Default fallback ranker: returns candidates in Grep order (ordered by file path then line number)
/// with no relevance flag (FR10 fallback).
/// </summary>
public sealed class FallbackSearchRanker : ISearchRanker
{
    public static readonly FallbackSearchRanker Instance = new();

    public Task<SearchRankingResult> RankAsync(
        string query,
        IReadOnlyList<SearchHit> candidates,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sorted = candidates
            .OrderBy(h => h.FilePath, StringComparer.Ordinal)
            .ThenBy(h => h.LineNumber)
            .ToList();

        return Task.FromResult(new SearchRankingResult(sorted, NoRelevantHits: false));
    }
}
