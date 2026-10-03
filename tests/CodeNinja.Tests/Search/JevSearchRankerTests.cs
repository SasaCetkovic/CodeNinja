using System.Text;
using System.Text.Json;
using CodeNinja.Config;
using CodeNinja.Jev;
using CodeNinja.Search;

namespace CodeNinja.Tests.Search;

/// <summary>Records every request and answers through a delegate (or throws from it).</summary>
internal sealed class RecordingJevClient(Func<string, IReadOnlyList<JevQuestion>, CancellationToken, Task<JevResult>> respond)
    : IJevClient
{
    public List<(string State, IReadOnlyList<JevQuestion> Questions)> Requests { get; } = [];

    public Task<JevResult> AskAsync(string state, IReadOnlyList<JevQuestion> questions, CancellationToken cancellationToken)
    {
        lock (Requests) Requests.Add((state, questions));
        return respond(state, questions, cancellationToken);
    }

    public static RecordingJevClient Answering(JevResult result) => new((_, _, _) => Task.FromResult(result));

    public static RecordingJevClient Throwing(Exception exception) => new((_, _, _) => Task.FromException<JevResult>(exception));

    /// <summary>A confident or unconfident result for the <c>rank</c> choice and the <c>relevant</c> noul.</summary>
    public static JevResult Result(double? relevant, string? choice, double? confidence,
        IReadOnlyDictionary<string, double>? probabilities, bool includeRank = true, bool includeRelevant = true)
    {
        var answers = new Dictionary<string, JevAnswer>(StringComparer.Ordinal);
        if (includeRank) answers["rank"] = new JevAnswer("choice", Choice: choice, Confidence: confidence, Probabilities: probabilities);
        if (includeRelevant) answers["relevant"] = new JevAnswer("noul", Noul: relevant);
        using var raw = JsonDocument.Parse(JsonSerializer.Serialize(answers));
        return new JevResult("jev-1.13.0", answers, raw.RootElement.Clone());
    }
}

/// <summary>Captures diagnostics events.</summary>
internal sealed class CapturingJevDiagnostics : IHookDiagnostics
{
    public List<(string Kind, object Fields)> Events { get; } = [];

    public void Write(string kind, object fields)
    {
        lock (Events) Events.Add((kind, fields));
    }

    public JevDecisionLogEntry Single()
    {
        var (kind, fields) = Assert.Single(Events);
        Assert.Equal("jev", kind);
        return Assert.IsType<JevDecisionLogEntry>(fields);
    }
}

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
        RecordingJevClient client, JevSettings? settings = null)
    {
        var diagnostics = new CapturingJevDiagnostics();
        var jev = (settings ?? new JevSettings()) with { Enabled = true };
        return (new JevSearchRanker(new JevDecisions(client, jev, diagnostics), Root), client, diagnostics);
    }

    private static Task<SearchRankingResult> Rank(JevSearchRanker ranker, IReadOnlyList<SearchHit>? hits = null,
        string query = "where is Alpha", CancellationToken cancellationToken = default) =>
        ranker.RankAsync(query, hits ?? Candidates, cancellationToken);

    [Fact]
    public async Task Confident_Relevant_UsesJevOrderWithoutFlag()
    {
        var (ranker, client, diagnostics) = Create(RecordingJevClient.Answering(
            RecordingJevClient.Result(relevant: 0.9, choice: "h3", confidence: 0.85, H3H1H2)));

        var result = await Rank(ranker);

        Assert.Equal([GrepOrdered[2], GrepOrdered[0], GrepOrdered[1]], result.Hits);
        Assert.False(result.NoRelevantHits);
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.Equal("search.rerank", log.Point);
        Assert.False(log.FallbackUsed);
        Assert.Equal(0.85, log.Confidence);
        var chosen = Assert.IsType<SearchRerankChoice>(log.Chosen);
        Assert.Equal(["h3", "h1", "h2"], chosen.Order);
        Assert.False(chosen.NoRelevantHits);
    }

    [Fact]
    public async Task Confident_NoneRelevant_UsesJevOrderAndSetsFlag_EvenWithLowChoiceConfidence()
    {
        var (ranker, _, diagnostics) = Create(RecordingJevClient.Answering(
            RecordingJevClient.Result(relevant: 0.1, choice: "h3", confidence: 0.2, H3H1H2)));

        var result = await Rank(ranker);

        Assert.Equal([GrepOrdered[2], GrepOrdered[0], GrepOrdered[1]], result.Hits);
        Assert.True(result.NoRelevantHits);
        var log = diagnostics.Single();
        Assert.False(log.FallbackUsed);
        Assert.Equal(0.9, log.Confidence!.Value, 10);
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
    public async Task UncertainRelevance_FallsBack()
    {
        // p = 0.6 caps confidence at 0.6, below the 0.7 default, even with a sure choice.
        var (ranker, _, diagnostics) = Create(RecordingJevClient.Answering(
            RecordingJevClient.Result(relevant: 0.6, choice: "h3", confidence: 0.99, H3H1H2)));

        var result = await Rank(ranker);

        Assert.Equal(GrepOrdered, result.Hits);
        Assert.Equal(JevFallbackReasons.LowConfidence, diagnostics.Single().FallbackReason);
    }

    [Fact]
    public async Task ConfiguredThreshold_IsHonored()
    {
        var settings = new JevSettings(Search: new JevSearchSettings(new JevDecisionPointSettings(Threshold: 0.4)));
        var (ranker, _, _) = Create(RecordingJevClient.Answering(
            RecordingJevClient.Result(relevant: 0.9, choice: "h3", confidence: 0.5, H3H1H2)), settings);

        var result = await Rank(ranker);

        Assert.Equal([GrepOrdered[2], GrepOrdered[0], GrepOrdered[1]], result.Hits);
    }

    [Fact]
    public async Task NoKey_FallsBackWithOneNoKeyEvent()
    {
        string unset = "CN_JEV_UNSET_" + Guid.NewGuid().ToString("N");
        var diagnostics = new CapturingJevDiagnostics();
        var settings = new Settings(Jev: new JevSettings(ApiKey: "${" + unset + "}", Enabled: true));
        var ranker = new JevSearchRanker(JevDecisions.Create(settings, diagnostics), Root);

        var result = await Rank(ranker);

        Assert.Equal(GrepOrdered, result.Hits);
        Assert.False(result.NoRelevantHits);
        var log = diagnostics.Single();
        Assert.Equal("search.rerank", log.Point);
        Assert.True(log.FallbackUsed);
        Assert.Equal(JevFallbackReasons.NoKey, log.FallbackReason);
    }

    public static TheoryData<string> Failures() => ["timeout", "http", "missing-rank", "missing-relevant", "no-probabilities", "no-confidence", "no-noul"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task JevFailure_FallsBackToGrepOrder(string failure)
    {
        RecordingJevClient client = failure switch
        {
            "timeout" => new RecordingJevClient(async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("unreachable");
            }),
            "http" => RecordingJevClient.Throwing(new JevException("HTTP 529", 529)),
            "missing-rank" => RecordingJevClient.Answering(RecordingJevClient.Result(0.9, "h3", 0.9, H3H1H2, includeRank: false)),
            "missing-relevant" => RecordingJevClient.Answering(RecordingJevClient.Result(0.9, "h3", 0.9, H3H1H2, includeRelevant: false)),
            "no-probabilities" => RecordingJevClient.Answering(RecordingJevClient.Result(0.9, "h3", 0.9, null)),
            "no-confidence" => RecordingJevClient.Answering(RecordingJevClient.Result(0.9, "h3", null, H3H1H2)),
            _ => RecordingJevClient.Answering(RecordingJevClient.Result(null, "h3", 0.9, H3H1H2)),
        };
        // A 1 s timeout keeps the timeout case short; the runner rounds nothing below 1 s.
        var (ranker, _, diagnostics) = Create(client, new JevSettings(Timeout: 1));

        var result = await Rank(ranker);

        Assert.Equal(GrepOrdered, result.Hits);
        Assert.False(result.NoRelevantHits);
        Assert.Single(client.Requests);
        var log = diagnostics.Single();
        Assert.True(log.FallbackUsed);
        Assert.Equal(failure switch
        {
            "timeout" => JevFallbackReasons.Timeout,
            "http" => JevFallbackReasons.HttpError,
            _ => JevFallbackReasons.NoInterpretation
        }, log.FallbackReason);
    }

    [Fact]
    public async Task EmptyShortlist_ReturnsEmptyWithoutRequestOrEvent()
    {
        var (ranker, client, diagnostics) = Create(RecordingJevClient.Throwing(new InvalidOperationException("must not be called")));

        var result = await Rank(ranker, []);

        Assert.Empty(result.Hits);
        Assert.False(result.NoRelevantHits);
        Assert.Empty(client.Requests);
        Assert.Empty(diagnostics.Events);
    }

    [Fact]
    public async Task CallerCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var client = new RecordingJevClient(async (_, _, token) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });
        var (ranker, _, _) = Create(client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Rank(ranker, cancellationToken: cts.Token));
    }

    [Fact]
    public async Task Request_HasRankChoiceRelevantNoulAndParsableState()
    {
        string outside = Path.Combine(Path.GetTempPath(), "cn-rerank-zz-outside", "x.cs");
        SearchHit[] hits = [.. Candidates, new(outside, 4, "x")];
        var (ranker, client, _) = Create(RecordingJevClient.Answering(
            RecordingJevClient.Result(0.9, "h1", 0.9, new Dictionary<string, double>())));

        await Rank(ranker, hits);

        var (state, questions) = Assert.Single(client.Requests);
        Assert.Equal(2, questions.Count);
        var rank = Assert.IsType<ChoiceQuestion>(questions[0]);
        Assert.Equal("rank", rank.Id);
        Assert.Equal(["h1", "h2", "h3", "h4"], rank.Options.Keys);
        Assert.All(rank.Options, option => Assert.Equal("search hit " + option.Key, option.Value));
        var relevant = Assert.IsType<NoulQuestion>(questions[1]);
        Assert.Equal("relevant", relevant.Id);

        using var doc = JsonDocument.Parse(state);
        Assert.Equal(["query", "hits"], doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal("where is Alpha", doc.RootElement.GetProperty("query").GetString());
        var stateHits = doc.RootElement.GetProperty("hits").EnumerateArray().ToList();
        Assert.Equal(["h1", "h2", "h3", "h4"], stateHits.Select(h => h.GetProperty("id").GetString()));
        Assert.Equal(["a.cs:1", "a.cs:9", "b.cs:2", outside + ":4"], stateHits.Select(h => h.GetProperty("at").GetString()));
        Assert.Equal(["using System;", "void Alpha() {}", "class Beta { }", "x"], stateHits.Select(h => h.GetProperty("text").GetString()));
        Assert.All(stateHits, h => Assert.Equal(["id", "at", "text"], h.EnumerateObject().Select(p => p.Name)));
    }

    [Fact]
    public void Request_IsDeterministic()
    {
        var point = new SearchRerankPoint(Root);
        var input = new SearchRerankInput("q", GrepOrdered);

        var first = point.BuildRequest(input);
        var second = point.BuildRequest(input);

        Assert.Equal(first.State, second.State);
        Assert.Equal(first.Questions.Select(q => q.Id), second.Questions.Select(q => q.Id));
        Assert.Equal(first.Questions.Select(JevLimits.QuestionBytes), second.Questions.Select(JevLimits.QuestionBytes));
        Assert.Equal(first, JevLimits.Enforce(first));
    }

    [Fact]
    public async Task BigShortlist_TrimsSnippetsToFitOneRequest()
    {
        var hits = Enumerable.Range(1, 255)
            .Select(i => new SearchHit(P($"src/dir/file{i:D3}.cs"), i, new string((char)('a' + i % 26), 500)))
            .ToList();
        var (ranker, client, _) = Create(RecordingJevClient.Answering(
            RecordingJevClient.Result(0.9, "h1", 0.9, new Dictionary<string, double>())));

        await Rank(ranker, hits);

        var (state, questions) = Assert.Single(client.Requests);
        Assert.True(Encoding.UTF8.GetByteCount(state) + questions.Max(JevLimits.QuestionBytes) <= JevLimits.MaxStateAndQuestionBytes);
        Assert.DoesNotContain(JevLimits.TruncationMarker, state);
        using var doc = JsonDocument.Parse(state);
        var stateHits = doc.RootElement.GetProperty("hits").EnumerateArray().ToList();
        Assert.Equal(Enumerable.Range(1, 255).Select(i => "h" + i), stateHits.Select(h => h.GetProperty("id").GetString()));
        string text = stateHits[0].GetProperty("text").GetString()!;
        Assert.EndsWith("…", text);
        Assert.True(text.Length < 201);
        Assert.Equal(255, Assert.IsType<ChoiceQuestion>(questions[0]).Options.Count);
    }

    [Fact]
    public void Snippets_CollapseWhitespace_CapWithEllipsis_AndNeverSplitSurrogatePairs()
    {
        Assert.Equal("a b c", SearchRerankPoint.Snippet("  a \t b\r\n  c ", 200));
        Assert.Equal(new string('x', 200), SearchRerankPoint.Snippet(new string('x', 200), 200));
        Assert.Equal(new string('x', 200) + "…", SearchRerankPoint.Snippet(new string('x', 201), 200));
        Assert.Equal("…", SearchRerankPoint.Snippet("xy", 0));
        Assert.Equal("", SearchRerankPoint.Snippet("", 0));
        // "a😀b": cap 2 would end on the high surrogate, so the pair is dropped whole.
        Assert.Equal("a…", SearchRerankPoint.Snippet("a\U0001F600b", 2));
        Assert.Equal("a\U0001F600…", SearchRerankPoint.Snippet("a\U0001F600b", 3));
    }

    [Fact]
    public async Task Ties_KeepGrepOrder_AndChoiceLeads()
    {
        var (ranker, _, _) = Create(RecordingJevClient.Answering(RecordingJevClient.Result(0.9, "h2", 0.9,
            new Dictionary<string, double> { ["h1"] = 0.2, ["h2"] = 0.2, ["h3"] = 0.2 })));

        var result = await Rank(ranker);

        Assert.Equal([GrepOrdered[1], GrepOrdered[0], GrepOrdered[2]], result.Hits);
    }

    [Fact]
    public async Task MissingProbabilities_CountAsZero()
    {
        var (ranker, _, _) = Create(RecordingJevClient.Answering(RecordingJevClient.Result(0.9, "h1", 0.9,
            new Dictionary<string, double> { ["h3"] = 0.4 })));

        var result = await Rank(ranker);

        Assert.Equal([GrepOrdered[0], GrepOrdered[2], GrepOrdered[1]], result.Hits);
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

    [Fact]
    public async Task LoggedChosen_IsCompact_WithoutSnippets()
    {
        var (ranker, _, diagnostics) = Create(RecordingJevClient.Answering(
            RecordingJevClient.Result(0.9, "h3", 0.85, H3H1H2)));

        await Rank(ranker);

        string chosen = JsonSerializer.Serialize(diagnostics.Single().Chosen, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("""{"order":["h3","h1","h2"],"noRelevantHits":false}""", chosen);
    }

    [Fact]
    public async Task FallbackRanker_SharesGrepOrder()
    {
        Assert.Equal(GrepOrdered, FallbackSearchRanker.GrepOrder(Candidates));
        Assert.Equal(GrepOrdered, (await FallbackSearchRanker.Instance.RankAsync("q", Candidates, CancellationToken.None)).Hits);
    }
}
