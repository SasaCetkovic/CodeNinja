using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using CodeNinja.Decisions;

namespace CodeNinja.Agents;

/// <summary>One profile a child may be routed to: its configured name, its model id and its default effort.</summary>
public sealed record SubagentRouteCandidate(string Name, string? ModelId, string? DefaultEffort);

/// <summary>The <c>subagent.route</c> input: the routing request and the candidate profiles, in settings order.</summary>
public sealed record SubagentRouteInput(ChildRouteRequest Request, IReadOnlyList<SubagentRouteCandidate> Candidates);

/// <summary>
///     The <c>subagent.route</c> decision point: one request holding a <c>profile</c> choice over the candidate
///     profile names and an <c>effort</c> score over three task descriptions, lowest first, whose index is
///     <c>low/medium/high</c>. A confident profile pick is a <see cref="ChildRouteOpinion" /> naming it, with the effort only
///     when that score is confident too and the profile has a default effort; every other outcome is an empty opinion, so
///     the resolver falls through to the parent's profile and the profile's default effort.
/// </summary>
public sealed class SubagentRoutePoint : DecisionPoint<SubagentRouteInput, ChildRouteOpinion>
{
    private const string _ProfileQuestionId = "profile";
    private const string _EffortQuestionId = "effort";
    public const string Ellipsis = "…";

    private const string _Preamble =
        "The state is a task a coding agent delegates to a sub-agent: `task` is the delegated prompt, `agentType` the " +
        "sub-agent's type (or null) and `parentProfile` the model profile the delegating agent runs on.";

    private const string _ProfileInstructions =
        _Preamble + " Pick the model profile that matches how demanding `task` is: a small, fast profile for quick " +
        "mechanical work, a mid-sized one for typical changes, and the strongest one for hard or open-ended work.";

    private const string _EffortInstructions = _Preamble + " How much reasoning effort does `task` need?";

    /// <summary>The effort score's levels, lowest first; level <c>i</c> is the effort <see cref="_effortLevels" />[i].</summary>
    private static readonly IReadOnlyList<string> _effortCriteria =
    [
        "A quick, mechanical task with a clear answer: look something up, read or summarize a few files, or make a small, " +
        "well-specified edit.",
        "A typical task: a contained change, a focused investigation, or a fix whose cause is known, touching a few files.",
        "A hard or open-ended task: design work, debugging an unknown cause, a change across many files, or careful " +
        "reasoning about correctness."
    ];

    private static readonly IReadOnlyList<string> _effortLevels = ["low", "medium", "high"];

    public SubagentRoutePoint() : base(DecisionPointId.SubagentRoute)
    {
    }

    public override JsonTypeInfo<ChildRouteOpinion> ChosenTypeInfo => AgentsJsonContext.Diagnostics.TypeInfo<ChildRouteOpinion>();

    /// <summary>
    ///     The candidate profiles, deterministically from <see cref="Settings.Profiles" /> in enumeration order: aliases of an
    ///     earlier entry, profiles that do not resolve (e.g. an unset API-key variable) and resolved profiles
    ///     <paramref name="isUsable" /> rejects (e.g. a missing ChatGPT sign-in) are skipped, and the list is capped at
    ///     <see cref="DecisionLimits.MaxChoiceOptions" />.
    /// </summary>
    /// <param name="isUsable">Asked for each resolved profile; null accepts every one.</param>
    public static IReadOnlyList<SubagentRouteCandidate> Candidates(Settings settings, Func<Profile, bool>? isUsable = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var candidates = new List<SubagentRouteCandidate>();

        if (settings.Profiles == null)
        {
            return candidates;
        }

        var earlier = new List<Profile>();
        foreach (var (name, profile) in settings.Profiles)
        {
            if (candidates.Count >= DecisionLimits.MaxChoiceOptions)
            {
                break;
            }

            var alias = profile == null || earlier.Any(e => ReferenceEquals(e, profile) || e.Equals(profile));
            if (profile != null)
            {
                earlier.Add(profile);
            }

            if (alias || string.IsNullOrEmpty(name))
            {
                continue;
            }

            Profile resolved;
            try
            {
                resolved = ProfileResolver.ResolveProfile(settings, name);
            }
            catch (Exception)
            {
                continue;
            }

            if (isUsable != null && !isUsable(resolved))
            {
                continue;
            }

            candidates.Add(new SubagentRouteCandidate(name, resolved.ModelId, resolved.ReasoningEffort));
        }

        return candidates;
    }

    public override DecisionRequest BuildRequest(SubagentRouteInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var candidate in input.Candidates)
        {
            options[candidate.Name] = "model " + (candidate.ModelId ?? "unspecified") +
                                      ", default reasoning effort " + (candidate.DefaultEffort ?? "none");
        }

        DecisionQuestion[] questions =
        [
            new ChoiceQuestion(_ProfileQuestionId, _ProfileInstructions, options),
            new ScoreQuestion(_EffortQuestionId, _EffortInstructions, _effortCriteria)
        ];

        var budget = DecisionLimits.MaxStateAndQuestionBytes - questions.Max(DecisionLimits.QuestionBytes);

        return new DecisionRequest(BuildState(input.Request, budget), questions);
    }

    public override ChildRouteOpinion Fallback(SubagentRouteInput input)
    {
        return new ChildRouteOpinion();
    }

    public override DecisionInterpretation<ChildRouteOpinion>? Interpret(SubagentRouteInput input, DecisionResult result, double threshold)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Answers == null
            || !result.Answers.TryGetValue(_ProfileQuestionId, out var profile) || profile == null
            || profile.Confidence is not { } profileConfidence || double.IsNaN(profileConfidence)
            || profile.Choice is not { } choice
            || !input.Candidates.Any(c => string.Equals(c.Name, choice, StringComparison.Ordinal)))
        {
            return null;
        }

        // The decision is the profile's, so its confidence is the profile's. The effort rides along only when its own score
        // is confident and the profile has a default effort: a profile without one (e.g. a non-reasoning model) gets no
        // effort opinion, so no reasoning_effort is sent, and an unsure score leaves the effort to the profile default.
        var chosen = input.Candidates.First(c => string.Equals(c.Name, choice, StringComparison.Ordinal));
        var effortOpinion = chosen.DefaultEffort is not null
                            && result.Answers.TryGetValue(_EffortQuestionId, out var effort) && effort != null
                            && effort.Confidence is { } effortConfidence && effortConfidence >= threshold
                            && effort.Score is { } score && !double.IsNaN(score)
            ? EffortFor(score)
            : null;

        return new DecisionInterpretation<ChildRouteOpinion>(new ChildRouteOpinion(choice, effortOpinion), profileConfidence);
    }

    /// <summary>Maps the 0-based, probability-weighted level index to an effort: round half up, clamped to the scale.</summary>
    private static string EffortFor(double score)
    {
        return _effortLevels[(int)Math.Floor(Math.Clamp(score, 0, _effortLevels.Count - 1) + 0.5)];
    }

    /// <summary>
    ///     The state JSON, with the task collapsed and cut (rune-safe, with an ellipsis) so the state fits
    ///     <paramref name="budgetBytes" /> UTF-8 bytes.
    /// </summary>
    private static string BuildState(ChildRouteRequest request, int budgetBytes)
    {
        var task = DecisionText.Collapse(request.Prompt);

        string Serialize(string t)
        {
            return JsonSerializer.Serialize(new State(t, request.AgentType, request.ParentProfile), AgentsJsonContext.Wire.TypeInfo<State>());
        }

        bool Fits(string state)
        {
            return DecisionText.FitsUtf8(state, budgetBytes);
        }

        var full = Serialize(task);

        if (Fits(full))
        {
            return full;
        }

        // Rune boundaries, so a cut never splits a surrogate pair. Binary search the longest prefix that fits.
        var boundaries = new List<int>();
        var offset = 0;
        foreach (var rune in task.EnumerateRunes())
        {
            boundaries.Add(offset);
            offset += rune.Utf16SequenceLength;
        }

        int lo = 0, hi = boundaries.Count - 1;
        var best = Serialize(Ellipsis);
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            var candidate = Serialize(string.Concat(task.AsSpan(0, boundaries[mid]).TrimEnd(), Ellipsis));
            if (Fits(candidate))
            {
                best = candidate;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    internal sealed record State([property: JsonPropertyName("task")] string Task, [property: JsonPropertyName("agentType")] string? AgentType, [property: JsonPropertyName("parentProfile")] string ParentProfile);
}
