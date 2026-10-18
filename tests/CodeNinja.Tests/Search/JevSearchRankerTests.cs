using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Search;

namespace CodeNinja.Tests.Search;

/// <summary>
/// The <c>search.rerank</c> ranker: a confident answer reorders the shortlist (and may flag it none-relevant); a
/// low-confidence or malformed answer keeps Grep order, and the result is always a permutation of the candidates.
/// </summary>
public sealed class JevSearchRankerTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "cn-rerank-root");

    private static string P(string relative) => Path.Combine(Root, relative);

    // Deliberately passed out of Grep order: Grep order is a.cs:1 (h1), a.cs:9 (h2), b.cs:2 (h3).
    private static readonly SearchHit[] Candidates =
    [
        new(P("b.cs"), 2, "class   Beta\t{ }"),
        new(P("a.cs"), 9, "  void Alpha() {}  "),
        new(P("a.cs"), 1, "using System;")
    ];

    private static readonly SearchHit[] GrepOrdered = [Candidates[2], Candidates[1], Candidates[0]];

    private static readonly Dictionary<string, double> H3H1H2 = new() { ["h1"] = 0.3, ["h2"] = 0.05, ["h3"] = 0.65 };

    /// <summary>A ranker whose runner is opted in (<c>jev.enabled: true</c>) around <paramref name="client"/>.</summary>
    private static (JevSearchRanker Ranker, RecordingJevClient Client, CapturingJevDiagnostics Diagnostics) Create(
        RecordingJevClient client)
    {
        var diagnostics = new CapturingJevDiagnostics();
        return (new JevSearchRanker(new JevDecisions(client, new JevSettings(Enabled: true), diagnostics.LoggerFor<JevDecisions>()), Root), client, diagnostics);
    }

    private static Task<SearchRankingResult> Rank(JevSearchRanker ranker) =>
        ranker.RankAsync("where is Alpha", Candidates, CancellationToken.None);

    [Theory]
    [InlineData(0.9, 0.85, false, 0.85)]
    [InlineData(0.1, 0.2, true, 0.9)] // a confident "none relevant" wins even with a low choice confidence
    public async Task Confident_UsesJevOrder_AndFlagsOnlyNoneRelevant(double relevant, double choiceConfidence,
        bool noneRelevant, double confidence)
    {
        var (ranker, client, diagnostics) = Create(RecordingJevClient.Answering(
            RecordingJevClient.Result(relevant, "h3", choiceConfidence, H3H1H2)));

        var result = await Rank(ranker);

        Assert.Equal([GrepOrdered[2], GrepOrdered[0], GrepOrdered[1]], result.Hits);
        Assert.Equal(noneRelevant, result.NoRelevantHits);
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.Equal("search.rerank", log.Point);
        Assert.False(log.FallbackUsed);
        Assert.Equal(confidence, log.Confidence!.Value, 10);
        var chosen = Assert.IsType<SearchRerankChoice>(log.Chosen);
        Assert.Equal(["h3", "h1", "h2"], chosen.Order);
        Assert.Equal(noneRelevant, chosen.NoRelevantHits);
    }

    [Fact]
    public async Task LowChoiceConfidence_FallsBackToGrepOrder()
    {
        var (ranker, _, diagnostics) = Create(RecordingJevClient.Answering(
            RecordingJevClient.Result(relevant: 0.9, choice: "h3", confidence: 0.5, H3H1H2)));

        var result = await Rank(ranker);

        Assert.Equal(GrepOrdered, result.Hits);
        Assert.False(result.NoRelevantHits);
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(JevFallbackReasons.LowConfidence, log.FallbackReason);
        Assert.Equal(0.5, log.Confidence);
        Assert.Equal(["h1", "h2", "h3"], Assert.IsType<SearchRerankChoice>(log.Chosen).Order);
    }

    [Fact]
    public async Task UnknownChoiceId_IsIgnored_AndOrderIsAPermutation()
    {
        var (ranker, _, diagnostics) = Create(RecordingJevClient.Answering(RecordingJevClient.Result(0.9, "h9", 0.9,
            new Dictionary<string, double> { ["h9"] = 0.9, ["h2"] = 0.6, ["h3"] = 0.1, ["bogus"] = 1 })));

        var result = await Rank(ranker);

        Assert.Equal([GrepOrdered[1], GrepOrdered[2], GrepOrdered[0]], result.Hits);
        Assert.Equal(["h2", "h3", "h1"], Assert.IsType<SearchRerankChoice>(diagnostics.Single().Chosen).Order);
    }
}
