using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Jev;

namespace CodeNinja.Skills;

/// <summary>The <c>skill.hint</c> input: the user's prompt as typed and the catalog's skills, in catalog order.</summary>
public sealed record SkillHintInput(string Prompt, IReadOnlyList<SkillMetadata> Skills);

/// <summary>
///     The <c>skill.hint</c> decision point (FR12): one request holding a <c>skill</c> choice over the candidate skill names
///     and a <c>fits</c> noul ("does one listed skill clearly fit?"). The names and descriptions are listed in the state,
///     because a noul sees only the state. A confident fit is the chosen skill's name; a confident no-fit and every
///     fallback are null.
/// </summary>
public sealed class SkillHintPoint : JevDecisionPoint<SkillHintInput, string?>
{
    private const string _SkillQuestionId = "skill";
    private const string _FitsQuestionId = "fits";
    private const int _MaxPromptBytes = 8_000;
    private const int _MaxDescriptionChars = 1024;
    public const string Ellipsis = "…";

    private const string _Preamble =
        "The state holds a developer's request to a coding agent (\"request\") and the agent's available skills " +
        "(\"skills\"), each with a \"name\" and a \"description\".";

    private const string _SkillInstructions = _Preamble + " Pick the skill that best fits the request.";

    private const string _FitsInstructions =
        _Preamble + " Does one of the listed skills clearly fit the request, so the agent should use it?";

    private const string _FitsTrue = "A listed skill is clearly meant for this kind of request.";
    private const string _FitsFalse = "No listed skill is clearly meant for this request.";

    public SkillHintPoint() : base(JevPoint.SkillHint)
    {
    }

    /// <summary>The candidate skills: catalog order, distinct by name, at most <see cref="JevLimits.MaxChoiceOptions" />.</summary>
    public static IReadOnlyList<SkillMetadata> Candidates(IReadOnlyList<SkillMetadata> skills)
    {
        ArgumentNullException.ThrowIfNull(skills);

        return skills.Where(s => s != null && !string.IsNullOrEmpty(s.Name))
            .DistinctBy(s => s.Name, StringComparer.Ordinal)
            .Take(JevLimits.MaxChoiceOptions)
            .ToList();
    }

    /// <summary>The one-line user-message block naming <paramref name="name" />.</summary>
    public static string ContextBlock(string name)
    {
        return $"<cn-context kind=\"skill-hint\">The \"{name}\" skill looks relevant to this request; activate it with the " +
               $"{SkillActivation.Name} tool if it applies.</cn-context>";
    }

    public override JevRequest BuildRequest(SkillHintInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var candidates = Candidates(input.Skills);
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var skill in candidates)
        {
            options[skill.Name] = "skill " + skill.Name;
        }

        JevQuestion[] questions =
        [
            new ChoiceQuestion(_SkillQuestionId, _SkillInstructions, options),
            new NoulQuestion(_FitsQuestionId, _FitsInstructions, _FitsTrue, _FitsFalse)
        ];

        var questionBytes = questions.Max(JevLimits.QuestionBytes);
        var request = CutPrompt(input.Prompt);

        // Halve the description cap until state plus the longest question fits; JevLimits.Enforce truncates as a last resort.
        var state = BuildState(request, candidates, _MaxDescriptionChars);
        for (var cap = _MaxDescriptionChars / 2;
             cap >= 0 && Encoding.UTF8.GetByteCount(state) + questionBytes > JevLimits.MaxStateAndQuestionBytes;
             cap = cap == 0 ? -1 : cap / 2)
        {
            state = BuildState(request, candidates, cap);
        }

        // Still over at cap 0: cut the prompt further (same rule) so the state stays whole JSON, shrinking the prompt
        // budget by the overflow until it fits. JevLimits.Enforce remains the last resort.
        var over = Encoding.UTF8.GetByteCount(state) + questionBytes - JevLimits.MaxStateAndQuestionBytes;
        for (var promptBudget = Encoding.UTF8.GetByteCount(request) - over;
             over > 0 && promptBudget >= 0;
             promptBudget -= over)
        {
            request = CutPrompt(input.Prompt, promptBudget);
            state = BuildState(request, candidates, 0);
            over = Encoding.UTF8.GetByteCount(state) + questionBytes - JevLimits.MaxStateAndQuestionBytes;
        }

        return new JevRequest(state, questions);
    }

    public override string? Fallback(SkillHintInput input)
    {
        return null;
    }

    public override JevInterpretation<string?>? Interpret(SkillHintInput input, JevResult result)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Answers == null
            || !result.Answers.TryGetValue(_SkillQuestionId, out var skill) || skill == null
            || !result.Answers.TryGetValue(_FitsQuestionId, out var fits) || fits == null
            || skill.Confidence is not { } choiceConfidence || double.IsNaN(choiceConfidence)
            || fits.Noul is not { } p || double.IsNaN(p))
        {
            return null;
        }

        // Same scale combination as search.rerank: a confident "no" is 1 - p; a "yes" is only as sure as the pick.
        if (p < 0.5)
        {
            return new JevInterpretation<string?>(null, 1 - p);
        }

        if (skill.Choice is not { } choice
            || !Candidates(input.Skills).Any(s => string.Equals(s.Name, choice, StringComparison.Ordinal)))
        {
            return null;
        }

        return new JevInterpretation<string?>(choice, Math.Min(choiceConfidence, p));
    }

    /// <summary>Collapses whitespace, trims, and cuts rune-safe to at most <paramref name="maxBytes" /> UTF-8 bytes with an ellipsis.</summary>
    private static string CutPrompt(string? prompt, int maxBytes = _MaxPromptBytes)
    {
        var collapsed = JevText.Collapse(prompt);

        if (JevText.FitsUtf8(collapsed, maxBytes))
        {
            return collapsed;
        }

        var budget = Math.Max(0, maxBytes - Encoding.UTF8.GetByteCount(Ellipsis));

        return string.Concat(JevText.CutUtf8(collapsed, budget).TrimEnd(), Ellipsis);
    }

    /// <summary>Collapses whitespace, trims, and caps at <paramref name="cap" /> chars with an ellipsis, never splitting a surrogate pair.</summary>
    internal static string Description(string? text, int cap)
    {
        var collapsed = JevText.Collapse(text);

        if (collapsed.Length <= cap)
        {
            return collapsed;
        }

        var length = cap;
        if (length > 0 && char.IsHighSurrogate(collapsed[length - 1]))
        {
            length--;
        }

        return string.Concat(collapsed.AsSpan(0, length).TrimEnd(), Ellipsis);
    }

    private static string BuildState(string request, IReadOnlyList<SkillMetadata> candidates, int descriptionCap)
    {
        return JsonSerializer.Serialize(
            new State(request, candidates.Select(s => new StateSkill(s.Name, Description(s.Description, descriptionCap))).ToList()),
            JevWire.Options);
    }

    private sealed record State(
        [property: JsonPropertyName("request")]
        string Request,
        [property: JsonPropertyName("skills")]
        IReadOnlyList<StateSkill> Skills);

    private sealed record StateSkill(
        [property: JsonPropertyName("name")]
        string Name,
        [property: JsonPropertyName("description")]
        string Description);
}

/// <summary>
///     Turns one user prompt into an optional <c>skill-hint</c> block via the <c>skill.hint</c> Jev decision. With an empty
///     catalog it makes no call and logs nothing; otherwise it makes exactly one fail-open decision. Only a confident fit
///     yields a block.
/// </summary>
public sealed class JevSkillHinter
{
    private readonly JevDecisions _decisions;
    private readonly SkillHintPoint _point = new();

    public JevSkillHinter(JevDecisions decisions)
    {
        _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));
    }

    /// <summary>The <c>skill-hint</c> block for <paramref name="prompt" />, or null. Only caller cancellation throws.</summary>
    public async Task<string?> HintBlockAsync(string prompt, SkillCatalog catalog, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (catalog.Entries.Count == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return null;
        }

        var decision = await _decisions.RunAsync(_point, new SkillHintInput(prompt ?? string.Empty, catalog.Entries), cancellationToken)
            ;

        return !decision.FallbackUsed && decision.Value is { Length: > 0 } name ? SkillHintPoint.ContextBlock(name) : null;
    }
}
