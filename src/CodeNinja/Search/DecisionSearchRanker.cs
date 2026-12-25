using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Decisions;

namespace CodeNinja.Search;

public sealed record SearchRerankInput(string Query, IReadOnlyList<SearchHit> Hits);

// This value is logged, so keep snippets out of it.
public sealed record SearchRerankChoice(IReadOnlyList<string> Order, bool NoRelevantHits);

public sealed class SearchRerankPoint : DecisionPoint<SearchRerankInput, SearchRerankChoice>
{
    private const string _RankQuestionId = "rank";
    private const string _RelevantQuestionId = "relevant";
    private const int _MaxSnippetChars = 200;
    public const string Ellipsis = "…";

    private const string _Preamble =
        "The state is a code search. `query` is the regular expression the developer searched for, so every hit matches " +
        "it; `hits` lists the matching lines, each with an `id`, its location `at` (file:line) and its line `text`.";

    private const string _RankInstructions =
        _Preamble + " Pick the hit that best matches what the developer is most likely looking for with this query (for a " +
        "name, usually its definition or main use rather than an incidental mention).";

    private const string _RelevantInstructions =
        _Preamble + " Does at least one hit contain what the developer most likely wants to find with this query? For a " +
        "name, that is usually its definition or a real use in code; for a marker, a phrase or a setting, it is that text itself.";

    private const string _RelevantTrue = "At least one hit is what the query is after.";

    private const string _RelevantFalse =
        "Every hit is only a leftover mention: a note that it was removed, renamed or moved, or commented-out code.";

    private readonly string _projectRoot;

    public SearchRerankPoint(string projectRoot) : base(DecisionPointId.SearchRerank)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        _projectRoot = Path.GetFullPath(projectRoot);
    }

    public override JsonElement? FormatChosen(SearchRerankChoice value)
    {
        return JsonSerializer.SerializeToElement(value, SearchJsonContext.Diagnostics.SearchRerankChoice);
    }

    private static string HitId(int index)
    {
        return "h" + (index + 1).ToString(CultureInfo.InvariantCulture);
    }

    public override DecisionRequest BuildRequest(SearchRerankInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        // The relevance noul sees only the state, so put hit descriptions there instead of in the options.
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < input.Hits.Count; i++)
        {
            options[HitId(i)] = null;
        }

        DecisionQuestion[] questions =
        [
            new ChoiceQuestion(_RankQuestionId, _RankInstructions, options),
            new NoulQuestion(_RelevantQuestionId, _RelevantInstructions, _RelevantTrue, _RelevantFalse)
        ];

        var questionBytes = questions.Max(DecisionLimits.QuestionBytes);

        // Shorten snippets first so DecisionLimits.Enforce doesn't cut off the last hits.
        var state = BuildState(input, _MaxSnippetChars);
        for (var cap = _MaxSnippetChars / 2;
             cap >= 0 && state.Utf8ByteCount() + questionBytes > DecisionLimits.MaxStateAndQuestionBytes;
             cap = cap == 0 ? -1 : cap / 2)
        {
            state = BuildState(input, cap);
        }

        return new DecisionRequest(state, questions);
    }

    public override SearchRerankChoice Fallback(SearchRerankInput input)
    {
        return new SearchRerankChoice(Enumerable.Range(0, input.Hits.Count).Select(HitId).ToList(), NoRelevantHits: false);
    }

    public override DecisionInterpretation<SearchRerankChoice>? Interpret(SearchRerankInput input, DecisionResult result, double threshold)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Answers == null
            || !result.Answers.TryGetValue(_RankQuestionId, out var rank) || rank == null
            || !result.Answers.TryGetValue(_RelevantQuestionId, out var relevant) || relevant == null
            || rank.Probabilities == null
            || relevant.Noul is not { } p || double.IsNaN(p))
        {
            return null;
        }

        var ids = Enumerable.Range(0, input.Hits.Count).Select(HitId).ToList();
        var first = rank.Choice != null && ids.Contains(rank.Choice, StringComparer.Ordinal) ? rank.Choice : null;

        // OrderByDescending is stable, so equal probabilities keep Grep order.
        var rest = ids.Where(id => !string.Equals(id, first, StringComparison.Ordinal))
            .OrderByDescending(id => rank.Probabilities.TryGetValue(id, out var probability) && !double.IsNaN(probability)
                ? probability
                : 0d);

        var order = (first == null ? rest : rest.Prepend(first)).ToList();

        // Use relevance for confidence: many good hits can split the vote for first place.
        return new DecisionInterpretation<SearchRerankChoice>(new SearchRerankChoice(order, NoRelevantHits: p < 0.5), Math.Max(p, 1 - p));
    }

    private DecisionState BuildState(SearchRerankInput input, int snippetCap)
    {
        var hits = input.Hits.Select((hit, index) => new StateHit(HitId(index), Location(hit), Snippet(hit.LineContent, snippetCap)));

        return DecisionState.FromObject(new State(input.Query, hits.ToList()), SearchJsonContext.Wire.State);
    }

    private string Location(SearchHit hit)
    {
        var path = Path.GetFullPath(hit.FilePath);
        var at = ProjectPaths.TryRelative(_projectRoot, path) switch
        {
            null => path,
            "" => ".",
            var relative => relative
        };

        return at + ":" + hit.LineNumber.ToString(CultureInfo.InvariantCulture);
    }

    private static string Snippet(string? text, int cap)
    {
        var collapsed = DecisionText.Collapse(text);

        if (collapsed.Length <= cap)
        {
            return collapsed;
        }

        var length = cap;
        if (length > 0 && char.IsHighSurrogate(collapsed[length - 1]))
        {
            length--;
        }

        return string.Concat(collapsed.AsSpan(0, length), Ellipsis);
    }

    internal sealed record State([property: JsonPropertyName("query")] string Query, [property: JsonPropertyName("hits")] IReadOnlyList<StateHit> Hits);

    internal sealed record StateHit([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("at")] string At, [property: JsonPropertyName("text")] string Text);
}

public sealed class DecisionSearchRanker : ISearchRanker
{
    private readonly IDecisionRunner _decisions;
    private readonly SearchRerankPoint _point;

    public DecisionSearchRanker(IDecisionRunner decisions, string projectRoot)
    {
        _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));
        _point = new SearchRerankPoint(projectRoot);
    }

    public async Task<SearchRankingResult> RankAsync(string query, IReadOnlyList<SearchHit> candidates, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var hits = FallbackSearchRanker.GrepOrder(candidates);
        if (hits.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return new SearchRankingResult(hits);
        }

        var decision = await _decisions.RunAsync(_point, new SearchRerankInput(query ?? string.Empty, hits), cancellationToken);

        return Map(hits, decision.Value);
    }

    // A ranking must never drop or duplicate hits.
    private static SearchRankingResult Map(IReadOnlyList<SearchHit> hits, SearchRerankChoice? choice)
    {
        if (choice?.Order is { } order && order.Count == hits.Count)
        {
            var seen = new bool[hits.Count];
            var ranked = new List<SearchHit>(hits.Count);
            foreach (var id in order)
            {
                if (id is not { Length: > 1 } || id[0] != 'h'
                                              || !int.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                                              || number < 1 || number > hits.Count || seen[number - 1])
                {
                    return new SearchRankingResult(hits);
                }

                seen[number - 1] = true;
                ranked.Add(hits[number - 1]);
            }

            return new SearchRankingResult(ranked, choice.NoRelevantHits);
        }

        return new SearchRankingResult(hits);
    }
}
