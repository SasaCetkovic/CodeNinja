using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Decisions;

namespace CodeNinja.Skills;

/// <summary>The <c>skill.hint</c> input: the user's prompt as typed and the catalog's skills, in catalog order.</summary>
public sealed record SkillHintInput(string Prompt, IReadOnlyList<SkillMetadata> Skills);

/// <summary>
///     The <c>skill.hint</c> decision point: one request holding a <c>skill</c> choice over the candidate skill names
///     and a <c>fits</c> noul ("does one listed skill clearly fit?"). The names and descriptions are listed in the state,
///     because a noul sees only the state, so the choice's options carry no descriptions. A confident fit is the chosen
///     skill's name; a confident no-fit and every fallback are null.
/// </summary>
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

    /// <summary>None: a skill name is written as it is.</summary>
    public override JsonTypeInfo<string?>? ChosenTypeInfo => null;

    /// <summary>The candidate skills: catalog order, distinct by name, at most <see cref="DecisionLimits.MaxChoiceOptions" />.</summary>
    public static IReadOnlyList<SkillMetadata> Candidates(IReadOnlyList<SkillMetadata> skills)
    {
        ArgumentNullException.ThrowIfNull(skills);

        return skills.Where(s => s != null && !string.IsNullOrEmpty(s.Name))
            .DistinctBy(s => s.Name, StringComparer.Ordinal)
            .Take(DecisionLimits.MaxChoiceOptions)
            .ToList();
    }

    /// <summary>The one-line user-message block naming <paramref name="name" />.</summary>
    public static string ContextBlock(string name)
    {
        return $"<cn-context kind=\"skill-hint\">The \"{name}\" skill looks relevant to this request; activate it with the " +
               $"{SkillActivation.Name} tool if it applies.</cn-context>";
    }

    public override DecisionRequest BuildRequest(SkillHintInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var candidates = Candidates(input.Skills);
        // The state lists each skill's description, so the options need none of their own.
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

        var questionBytes = questions.Max(DecisionLimits.QuestionBytes);
        var request = CutPrompt(input.Prompt);

        // Halve the description cap until state plus the longest question fits; DecisionLimits.Enforce truncates as a last resort.
        var state = BuildState(request, candidates, _MaxDescriptionChars);
        for (var cap = _MaxDescriptionChars / 2;
             cap >= 0 && Encoding.UTF8.GetByteCount(state) + questionBytes > DecisionLimits.MaxStateAndQuestionBytes;
             cap = cap == 0 ? -1 : cap / 2)
        {
            state = BuildState(request, candidates, cap);
        }

        // Still over at cap 0: cut the prompt further (same rule) so the state stays whole JSON, shrinking the prompt
        // budget by the overflow until it fits. DecisionLimits.Enforce remains the last resort.
        var over = Encoding.UTF8.GetByteCount(state) + questionBytes - DecisionLimits.MaxStateAndQuestionBytes;
        for (var promptBudget = Encoding.UTF8.GetByteCount(request) - over;
             over > 0 && promptBudget >= 0;
             promptBudget -= over)
        {
            request = CutPrompt(input.Prompt, promptBudget);
            state = BuildState(request, candidates, 0);
            over = Encoding.UTF8.GetByteCount(state) + questionBytes - DecisionLimits.MaxStateAndQuestionBytes;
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

        // The noul's probability goes on the choice's confidence scale, |2p - 1| (0 at an even split, 1 at certainty):
        // a "no" is 1 - 2p, and a "yes" is only as sure as the weaker of it and the pick.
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

    /// <summary>Collapses whitespace, trims, and cuts rune-safe to at most <paramref name="maxBytes" /> UTF-8 bytes with an ellipsis.</summary>
    private static string CutPrompt(string? prompt, int maxBytes = _MaxPromptBytes)
    {
        var collapsed = DecisionText.Collapse(prompt);

        if (DecisionText.FitsUtf8(collapsed, maxBytes))
        {
            return collapsed;
        }

        var budget = Math.Max(0, maxBytes - Encoding.UTF8.GetByteCount(Ellipsis));

        return string.Concat(DecisionText.CutUtf8(collapsed, budget).TrimEnd(), Ellipsis);
    }

    /// <summary>Collapses whitespace, trims, and caps at <paramref name="cap" /> chars with an ellipsis, never splitting a surrogate pair.</summary>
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

    private static string BuildState(string request, IReadOnlyList<SkillMetadata> candidates, int descriptionCap)
    {
        return JsonSerializer.Serialize(
            new State(request, candidates.Select(s => new StateSkill(s.Name, Description(s.Description, descriptionCap))).ToList()),
            SkillsJsonContext.Wire.GetTypeInfo<State>());
    }

    internal sealed record State([property: JsonPropertyName("request")] string Request, [property: JsonPropertyName("skills")] IReadOnlyList<StateSkill> Skills);

    internal sealed record StateSkill([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("description")] string Description);
}
