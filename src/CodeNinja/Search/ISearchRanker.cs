namespace CodeNinja.Search;

/// <summary>
///     Result of ranking search candidates. <c>Withheld</c> counts the deduplicated shortlist entries dropped because they
///     come from sensitive files; the search engine sets it after ranking, and rankers never set it.
/// </summary>
public sealed record SearchRankingResult(
    IReadOnlyList<SearchHit> Hits,
    bool NoRelevantHits = false,
    int Withheld = 0);

/// <summary>
///     Ranking seam for search candidate results (FR10).
/// </summary>
public interface ISearchRanker
{
    /// <summary>
    ///     Ranks candidate hits for the given query.
    /// </summary>
    Task<SearchRankingResult> RankAsync(
        string query,
        IReadOnlyList<SearchHit> candidates,
        CancellationToken cancellationToken);
}

/// <summary>
///     Default fallback ranker: returns candidates in Grep order (ordered by file path then line number)
///     with no relevance flag (FR10 fallback).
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

        return Task.FromResult(new SearchRankingResult(GrepOrder(candidates), false));
    }

    /// <summary>
    ///     The one definition of Grep order: <see cref="SearchHit.FilePath" /> (ordinal), then
    ///     <see cref="SearchHit.LineNumber" />. The sort is stable, so equal keys keep their input order.
    /// </summary>
    public static IReadOnlyList<SearchHit> GrepOrder(IEnumerable<SearchHit> hits)
    {
        ArgumentNullException.ThrowIfNull(hits);

        return hits
            .OrderBy(h => h.FilePath, StringComparer.Ordinal)
            .ThenBy(h => h.LineNumber)
            .ToList();
    }
}