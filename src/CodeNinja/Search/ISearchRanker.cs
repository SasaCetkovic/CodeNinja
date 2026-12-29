namespace CodeNinja.Search;

// Only the engine knows how many sensitive hits it withheld from the ranker.
public sealed record SearchRankingResult(IReadOnlyList<SearchHit> Hits, bool NoRelevantHits = false, int Withheld = 0);

public interface ISearchRanker
{
    Task<SearchRankingResult> RankAsync(string query, IReadOnlyList<SearchHit> candidates, CancellationToken cancellationToken);
}

public sealed class FallbackSearchRanker : ISearchRanker
{
    public static readonly FallbackSearchRanker Instance = new();

    public Task<SearchRankingResult> RankAsync(string query, IReadOnlyList<SearchHit> candidates, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(new SearchRankingResult(GrepOrder(candidates)));
    }

    public static IReadOnlyList<SearchHit> GrepOrder(IEnumerable<SearchHit> hits)
    {
        ArgumentNullException.ThrowIfNull(hits);

        return OrderedHits(hits).ToList();
    }

    internal static IOrderedEnumerable<SearchHit> OrderedHits(IEnumerable<SearchHit> hits) =>
        hits.OrderBy(h => h.FilePath, StringComparer.Ordinal).ThenBy(h => h.LineNumber);
}