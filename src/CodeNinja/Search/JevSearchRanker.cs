using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNinja.Jev;

namespace CodeNinja.Search;

/// <summary>
/// The <c>search.rerank</c> input: the query and the shortlist, in Grep order. Hit <c>hN</c> is <c>Hits[N-1]</c>.
/// </summary>
public sealed record SearchRerankInput(string Query, IReadOnlyList<SearchHit> Hits);

/// <summary>
/// The <c>search.rerank</c> decision, and the compact value that gets logged: the hit order as ids plus the flag.
/// Never carries hits or snippets.
/// </summary>
public sealed record SearchRerankChoice(IReadOnlyList<string> Order, bool NoRelevantHits);

/// <summary>
/// The <c>search.rerank</c> decision point (FR10): one request holding a <c>rank</c> choice over the shortlist and a
/// <c>relevant</c> noul ("does at least one hit answer the query?"). The hits are listed in the state, because a noul
/// sees only the state.
/// </summary>
public sealed class SearchRerankPoint : JevDecisionPoint<SearchRerankInput, SearchRerankChoice>
{
    public const string RankQuestionId = "rank";
    public const string RelevantQuestionId = "relevant";
    public const int MaxSnippetChars = 200;
    public const string Ellipsis = "…";

    private const string RankInstructions =
        "The state is a code search: \"query\" is what the developer searched for, and \"hits\" lists the matching " +
        "lines, each with an \"id\", its location \"at\" (file:line) and its line \"text\". " +
        "Pick the hit that best answers the query.";

    private const string RelevantInstructions =
        "The state is a code search: \"query\" is what the developer searched for, and \"hits\" lists the matching " +
        "lines, each with an \"id\", its location \"at\" (file:line) and its line \"text\". " +
        "Does at least one hit answer the query?";

    private const string RelevantTrue = "At least one listed hit is what the query is looking for.";
    private const string RelevantFalse = "None of the listed hits is what the query is looking for.";

    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly string _projectRoot;

    public SearchRerankPoint(string projectRoot) : base(JevPoint.SearchRerank)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
    }

    /// <summary>The id of the hit at zero-based Grep-order <paramref name="index"/>.</summary>
    public static string HitId(int index) => "h" + (index + 1).ToString(CultureInfo.InvariantCulture);

    public override JevRequest BuildRequest(SearchRerankInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < input.Hits.Count; i++)
        {
            string id = HitId(i);
            options[id] = "search hit " + id;
        }

        JevQuestion[] questions =
        [
            new ChoiceQuestion(RankQuestionId, RankInstructions, options),
            new NoulQuestion(RelevantQuestionId, RelevantInstructions, RelevantTrue, RelevantFalse)
        ];
        int questionBytes = questions.Max(JevLimits.QuestionBytes);

        // Halve the snippet cap until state plus the longest question fits; JevLimits.Enforce truncates as a last resort.
        string state = BuildState(input, MaxSnippetChars);
        for (int cap = MaxSnippetChars / 2;
             cap >= 0 && Encoding.UTF8.GetByteCount(state) + questionBytes > JevLimits.MaxStateAndQuestionBytes;
             cap = cap == 0 ? -1 : cap / 2)
        {
            state = BuildState(input, cap);
        }

        return new JevRequest(state, questions);
    }

    public override SearchRerankChoice Fallback(SearchRerankInput input) =>
        new(Enumerable.Range(0, input.Hits.Count).Select(HitId).ToList(), NoRelevantHits: false);

    public override JevInterpretation<SearchRerankChoice>? Interpret(SearchRerankInput input, JevResult result)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(result);
        if (result.Answers == null
            || !result.Answers.TryGetValue(RankQuestionId, out var rank) || rank == null
            || !result.Answers.TryGetValue(RelevantQuestionId, out var relevant) || relevant == null
            || rank.Confidence is not { } choiceConfidence || rank.Probabilities == null
            || relevant.Noul is not { } p
            || double.IsNaN(choiceConfidence) || double.IsNaN(p))
        {
            return null;
        }

        var ids = Enumerable.Range(0, input.Hits.Count).Select(HitId).ToList();
        string? first = rank.Choice != null && ids.Contains(rank.Choice, StringComparer.Ordinal) ? rank.Choice : null;
        // OrderByDescending is stable, so equal probabilities keep Grep order.
        var rest = ids.Where(id => !string.Equals(id, first, StringComparison.Ordinal))
            .OrderByDescending(id => rank.Probabilities.TryGetValue(id, out double probability) && !double.IsNaN(probability)
                ? probability : 0d);
        var order = (first == null ? rest : rest.Prepend(first)).ToList();

        // A noul probability and a choice confidence are combined on one comparable scale (see the spec's Design Notes).
        return p < 0.5
            ? new JevInterpretation<SearchRerankChoice>(new SearchRerankChoice(order, NoRelevantHits: true), 1 - p)
            : new JevInterpretation<SearchRerankChoice>(new SearchRerankChoice(order, NoRelevantHits: false),
                Math.Min(choiceConfidence, p));
    }

    private string BuildState(SearchRerankInput input, int snippetCap)
    {
        var hits = input.Hits.Select((hit, index) => new StateHit(HitId(index), Location(hit), Snippet(hit.LineContent, snippetCap)));
        return JsonSerializer.Serialize(new State(input.Query, hits.ToList()), JevWire.Options);
    }

    private string Location(SearchHit hit)
    {
        string path = Path.GetFullPath(hit.FilePath);
        string relative = Path.GetRelativePath(_projectRoot, path);
        bool outside = Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal);
        string at = outside ? path : relative.Replace(Path.DirectorySeparatorChar, '/');
        return at + ":" + hit.LineNumber.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Collapses whitespace runs, trims, and caps at <paramref name="cap"/> chars with an ellipsis, never splitting a surrogate pair.</summary>
    public static string Snippet(string? text, int cap)
    {
        string collapsed = WhitespaceRun.Replace(text ?? string.Empty, " ").Trim();
        if (collapsed.Length <= cap)
        {
            return collapsed;
        }

        int length = cap;
        if (length > 0 && char.IsHighSurrogate(collapsed[length - 1]))
        {
            length--;
        }

        return string.Concat(collapsed.AsSpan(0, length), Ellipsis);
    }

    private sealed record State(
        [property: System.Text.Json.Serialization.JsonPropertyName("query")] string Query,
        [property: System.Text.Json.Serialization.JsonPropertyName("hits")] IReadOnlyList<StateHit> Hits);

    private sealed record StateHit(
        [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
        [property: System.Text.Json.Serialization.JsonPropertyName("at")] string At,
        [property: System.Text.Json.Serialization.JsonPropertyName("text")] string Text);
}

/// <summary>
/// <see cref="ISearchRanker"/> backed by the <c>search.rerank</c> Jev decision. A confident answer reorders the
/// shortlist into Jev's order and may set <see cref="SearchRankingResult.NoRelevantHits"/>; every other outcome keeps
/// Grep order with no flag. The result is always a permutation of the candidates.
/// </summary>
public sealed class JevSearchRanker : ISearchRanker
{
    private readonly JevDecisions _decisions;
    private readonly SearchRerankPoint _point;

    public JevSearchRanker(JevDecisions decisions, string projectRoot)
    {
        _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));
        _point = new SearchRerankPoint(projectRoot);
    }

    public async Task<SearchRankingResult> RankAsync(
        string query,
        IReadOnlyList<SearchHit> candidates,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var hits = FallbackSearchRanker.GrepOrder(candidates);
        if (hits.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new SearchRankingResult(hits, NoRelevantHits: false);
        }

        var decision = await _decisions.RunAsync(_point, new SearchRerankInput(query ?? string.Empty, hits), cancellationToken)
            .ConfigureAwait(false);
        return Map(hits, decision.Value);
    }

    /// <summary>Maps ids back to hits; any id set that is not a permutation of the shortlist yields Grep order.</summary>
    private static SearchRankingResult Map(IReadOnlyList<SearchHit> hits, SearchRerankChoice? choice)
    {
        if (choice?.Order is { } order && order.Count == hits.Count)
        {
            var seen = new bool[hits.Count];
            var ranked = new List<SearchHit>(hits.Count);
            foreach (string id in order)
            {
                if (id is not { Length: > 1 } || id[0] != 'h'
                    || !int.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int number)
                    || number < 1 || number > hits.Count || seen[number - 1])
                {
                    return new SearchRankingResult(hits, NoRelevantHits: false);
                }

                seen[number - 1] = true;
                ranked.Add(hits[number - 1]);
            }

            return new SearchRankingResult(ranked, choice.NoRelevantHits);
        }

        return new SearchRankingResult(hits, NoRelevantHits: false);
    }
}
