using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Decisions;

namespace CodeNinja.Skills;

public sealed record SkillHintInput(string Prompt, IReadOnlyList<SkillMetadata> Skills);

public sealed class SkillHintPoint : DecisionPoint<SkillHintInput, string?>
{
    private const string _SkillQuestionId = "skill";
    private const string _FitsQuestionId = "fits";
    private const int _MaxPromptBytes = 8_000;
    private const int _MaxDescriptionChars = 1024;
    public const string Ellipsis = "…";

    private const string _Preamble =
        "The state holds a developer's request to a coding agent (`request`) and the agent's available skills " +
        "(`skills`), each with a `name` and a `description`.";

    private const string _SkillInstructions = _Preamble + " Pick the skill that best fits the request.";

    private const string _FitsInstructions =
        _Preamble + " Does one of the listed skills clearly fit the request, so the agent should use it?";

    private const string _FitsTrue = "A listed skill is clearly meant for this kind of request.";
    private const string _FitsFalse = "No listed skill is clearly meant for this request.";

    public SkillHintPoint() : base(DecisionPointId.SkillHint)
    {
    }

    public override JsonElement? FormatChosen(string? value)
    {
        return value is null ? null : JsonValues.FromString(value);
    }

    public static IReadOnlyList<SkillMetadata> Candidates(IReadOnlyList<SkillMetadata> skills)
    {
        ArgumentNullException.ThrowIfNull(skills);

        return skills.Where(s => s != null && !string.IsNullOrEmpty(s.Name))
            .DistinctBy(s => s.Name, StringComparer.Ordinal)
            .Take(DecisionLimits.MaxChoiceOptions)
            .ToList();
    }

    public static string ContextBlock(string name)
    {
        return $"<cn-context kind=\"skill-hint\">The \"{name}\" skill looks relevant to this request; activate it with the " +
               $"{SkillActivation.Name} tool if it applies.</cn-context>";
    }

    public override DecisionRequest BuildRequest(SkillHintInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var candidates = Candidates(input.Skills);
        // The fits question sees only the state, so descriptions belong there rather than in the choice options.
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var skill in candidates)
        {
            options[skill.Name] = null;
        }

        DecisionQuestion[] questions =
        [
            new ChoiceQuestion(_SkillQuestionId, _SkillInstructions, options),
            new NoulQuestion(_FitsQuestionId, _FitsInstructions, _FitsTrue, _FitsFalse)
        ];

        var stateBudget = DecisionLimits.MaxStateAndQuestionBytes - questions.Max(DecisionLimits.QuestionBytes);
        var request = CutPrompt(DecisionText.Collapse(input.Prompt), _MaxPromptBytes);

        // Trim individual fields so the state stays valid JSON within the byte limit.
        var state = BuildState(request, candidates, _MaxDescriptionChars);
        for (var cap = _MaxDescriptionChars / 2; cap >= 0 && state.Utf8ByteCount() > stateBudget; cap = cap == 0 ? -1 : cap / 2)
        {
            state = BuildState(request, candidates, cap);
        }

        var excess = state.Utf8ByteCount() - stateBudget;
        if (excess > 0)
        {
            state = BuildState(FitPrompt(request, excess), candidates, 0);
        }

        return new DecisionRequest(state, questions);
    }

    public override string? Fallback(SkillHintInput input)
    {
        return null;
    }

    public override DecisionInterpretation<string?>? Interpret(SkillHintInput input, DecisionResult result, double threshold)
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

        // On the choice's confidence scale an even split is zero. A hint requires confidence in both fit and choice.
        if (p < 0.5)
        {
            return new DecisionInterpretation<string?>(null, 1 - 2 * p);
        }

        if (skill.Choice is not { } choice
            || !Candidates(input.Skills).Any(s => string.Equals(s.Name, choice, StringComparison.Ordinal)))
        {
            return null;
        }

        return new DecisionInterpretation<string?>(choice, Math.Min(choiceConfidence, 2 * p - 1));
    }

    private static string FitPrompt(string request, int excess)
    {
        // Escaping can make the excess larger than the entire unquoted prompt. Measure just the
        // quoted field as we search, rather than serializing all the skill descriptions again.
        var budget = Encoding.UTF8.GetByteCount(JsonText.Quote(request)) - excess;
        int lo = 1, hi = Encoding.UTF8.GetByteCount(request) - 1;
        string? best = null;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var prefix = CutPrompt(request, mid);
            if (DecisionText.FitsUtf8(JsonText.Quote(prefix), budget))
            {
                best = prefix;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best is null or Ellipsis ? throw new DecisionRequestException("The skill catalog leaves no room for the request.") : best;
    }

    private static string CutPrompt(string collapsed, int maxBytes)
    {
        if (DecisionText.FitsUtf8(collapsed, maxBytes))
        {
            return collapsed;
        }

        var budget = Math.Max(0, maxBytes - Encoding.UTF8.GetByteCount(Ellipsis));

        return string.Concat(DecisionText.CutUtf8(collapsed, budget).TrimEnd(), Ellipsis);
    }

    internal static string Description(string? text, int cap)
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

        return string.Concat(collapsed.AsSpan(0, length).TrimEnd(), Ellipsis);
    }

    private static DecisionState BuildState(string request, IReadOnlyList<SkillMetadata> candidates, int descriptionCap)
    {
        return DecisionState.FromObject(
            new State(request, candidates.Select(s => new StateSkill(s.Name, Description(s.Description, descriptionCap))).ToList()),
            SkillsJsonContext.Wire.State);
    }

    internal sealed record State([property: JsonPropertyName("request")] string Request, [property: JsonPropertyName("skills")] IReadOnlyList<StateSkill> Skills);

    internal sealed record StateSkill([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("description")] string Description);
}
