using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Decisions;
using CodeNinja.Search;

namespace CodeNinja.Tests.Search;

/// <summary>
/// The <c>search.rerank</c> ranker: an answer whose relevant noul is confident either way reorders the shortlist (and may
/// flag it none-relevant), whatever the pick's own confidence; an unsure noul or a malformed answer keeps Grep order, and
/// the result is always a permutation of the candidates.
/// </summary>
public sealed class DecisionSearchRankerTests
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
    private static (DecisionSearchRanker Ranker, RecordingDecisionEngine Client, CapturingJevDiagnostics Diagnostics) Create(
        RecordingDecisionEngine client)
    {
        var diagnostics = new CapturingJevDiagnostics();
        return (new DecisionSearchRanker(new DecisionRunner(client, new JevSettings(Enabled: true), diagnostics.LoggerFor<DecisionRunner>(), TimeProvider.System), Root), client, diagnostics);
    }

    private static Task<SearchRankingResult> Rank(DecisionSearchRanker ranker) =>
        ranker.RankAsync("where is Alpha", Candidates, CancellationToken.None);

    /// <summary>The confidence is the relevant noul's top probability, max(p, 1 - p); the pick's confidence plays no part.</summary>
    [Theory]
    [InlineData(0.9, 0.85, false, 0.9)]
    [InlineData(0.9, 0.3, false, 0.9)] // the I/O matrix row: many hits, an unsure pick, the order still applies
    [InlineData(0.1, 0.2, true, 0.9)] // a confident "none relevant" is flagged and still reordered
    public async Task Confident_UsesJevOrder_AndFlagsOnlyNoneRelevant(double relevant, double choiceConfidence,
        bool noneRelevant, double confidence)
    {
        var (ranker, client, diagnostics) = Create(RecordingDecisionEngine.Answering(
            RecordingDecisionEngine.Result(relevant, "h3", choiceConfidence, H3H1H2)));

        var result = await Rank(ranker);

        Assert.Equal([GrepOrdered[2], GrepOrdered[0], GrepOrdered[1]], result.Hits);
        Assert.Equal(noneRelevant, result.NoRelevantHits);
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.Equal("search.rerank", log.Point);
        Assert.False(log.FallbackUsed);
        Assert.Equal(confidence, log.Confidence!.Value, 10);
        var chosen = log.Chosen!.Value.Deserialize(SearchJsonContext.Diagnostics.SearchRerankChoice)!;
        Assert.Equal(["h3", "h1", "h2"], chosen.Order);
        Assert.Equal(noneRelevant, chosen.NoRelevantHits);
    }

    [Theory]
    [InlineData(0.6, 0.6)]
    [InlineData(0.35, 0.65)]
    public async Task UnsureRelevantNoul_FallsBackToGrepOrder(double relevant, double confidence)
    {
        var (ranker, _, diagnostics) = Create(RecordingDecisionEngine.Answering(
            RecordingDecisionEngine.Result(relevant, choice: "h3", confidence: 0.99, H3H1H2)));

        var result = await Rank(ranker);

        Assert.Equal(GrepOrdered, result.Hits);
        Assert.False(result.NoRelevantHits);
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(DecisionFallbackReasons.LowConfidence, log.FallbackReason);
        Assert.Equal(confidence, log.Confidence!.Value, 10);
        Assert.Equal(["h1", "h2", "h3"], log.Chosen!.Value.Deserialize(SearchJsonContext.Diagnostics.SearchRerankChoice)!.Order);
    }

    /// <summary>The wire text: fields named in backticks, and the hit ids as options with null descriptions.</summary>
    [Fact]
    public async Task Request_NamesFieldsInBackticks_AndSendsNullOptionDescriptions()
    {
        var (ranker, client, _) = Create(RecordingDecisionEngine.Answering(RecordingDecisionEngine.Result(0.9, "h3", 0.9, H3H1H2)));

        await Rank(ranker);

        const string preamble = "The state is a code search. `query` is the regular expression the developer searched for, so " +
                                "every hit matches it; `hits` lists the matching lines, each with an `id`, its location `at` " +
                                "(file:line) and its line `text`.";
        var (_, questions) = Assert.Single(client.Requests);
        var rank = Assert.IsType<ChoiceQuestion>(questions[0]);
        Assert.Equal(preamble + " Pick the hit that best matches what the developer is most likely looking for with this query " +
                     "(for a name, usually its definition or main use rather than an incidental mention).", rank.Instructions);
        Assert.Equal(["h1", "h2", "h3"], rank.Options.Keys);
        Assert.All(rank.Options.Values, Assert.Null);
        Assert.EndsWith("\",\"criteria\":{\"h1\":null,\"h2\":null,\"h3\":null}}",
            JsonSerializer.Serialize(rank.ToWire(), DecisionsJsonContext.Wire.DecisionQuestionWire),
            StringComparison.Ordinal);
        var relevant = Assert.IsType<NoulQuestion>(questions[1]);
        Assert.Equal(preamble + " Does at least one hit contain what the developer most likely wants to find with this query? " +
                     "For a name, that is usually its definition or a real use in code; for a marker, a phrase or a setting, it " +
                     "is that text itself.", relevant.Instructions);
        Assert.Equal("At least one hit is what the query is after.", relevant.TrueCriteria);
        Assert.Equal("Every hit is only a leftover mention: a note that it was removed, renamed or moved, or commented-out code.",
            relevant.FalseCriteria);
    }

    [Fact]
    public async Task UnknownChoiceId_IsIgnored_AndOrderIsAPermutation()
    {
        var (ranker, _, diagnostics) = Create(RecordingDecisionEngine.Answering(RecordingDecisionEngine.Result(0.9, "h9", 0.9,
            new Dictionary<string, double> { ["h9"] = 0.9, ["h2"] = 0.6, ["h3"] = 0.1, ["bogus"] = 1 })));

        var result = await Rank(ranker);

        Assert.Equal([GrepOrdered[1], GrepOrdered[2], GrepOrdered[0]], result.Hits);
        Assert.Equal(["h2", "h3", "h1"], diagnostics.Single().Chosen!.Value.Deserialize(SearchJsonContext.Diagnostics.SearchRerankChoice)!.Order);
    }
}
