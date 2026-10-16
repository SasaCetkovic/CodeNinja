using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Config;
using CodeNinja.Jev;

namespace CodeNinja.Agents;

/// <summary>One profile Jev may route a child to: its configured name, its model id and its default effort.</summary>
public sealed record SubagentRouteCandidate(string Name, string? ModelId, string? DefaultEffort);

/// <summary>The <c>subagent.route</c> input: the routing request and the candidate profiles, in settings order.</summary>
public sealed record SubagentRouteInput(ChildRouteRequest Request, IReadOnlyList<SubagentRouteCandidate> Candidates);

/// <summary>
///     The <c>subagent.route</c> decision point (FR11): one request holding a <c>profile</c> choice over the candidate
///     profile names and an <c>effort</c> score over <c>low/medium/high</c>. A confident answer is a
///     <see cref="ChildRouteOpinion" /> naming both; every other outcome is an empty opinion, so the resolver falls through
///     to the parent's profile and the profile's default effort.
/// </summary>
public sealed class SubagentRoutePoint : JevDecisionPoint<SubagentRouteInput, ChildRouteOpinion>
{
    private const string _ProfileQuestionId = "profile";
    private const string _EffortQuestionId = "effort";
    public const string Ellipsis = "…";

    private const string _ProfileInstructions =
        "Pick the model profile best suited to the delegated task in the state: the cheapest, fastest one that can still do it well.";

    private const string _EffortInstructions = "How much reasoning effort does the delegated task in the state need?";

    private static readonly IReadOnlyList<string> _effortLevels = ["low", "medium", "high"];

    public SubagentRoutePoint() : base(JevPoint.SubagentRoute)
    {
    }

    /// <summary>
    ///     The candidate profiles, deterministically from <see cref="Settings.Profiles" /> in enumeration order: aliases of an
    ///     earlier entry, profiles that do not resolve (e.g. an unset API-key variable) and resolved profiles
    ///     <paramref name="isUsable" /> rejects (e.g. a missing ChatGPT sign-in) are skipped, and the list is capped at
    ///     <see cref="JevLimits.MaxChoiceOptions" />.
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
            if (candidates.Count >= JevLimits.MaxChoiceOptions)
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

    public override JevRequest BuildRequest(SubagentRouteInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var candidate in input.Candidates)
        {
            options[candidate.Name] = "model " + (candidate.ModelId ?? "unspecified") +
                                      ", default reasoning effort " + (candidate.DefaultEffort ?? "none");
        }

        JevQuestion[] questions =
        [
            new ChoiceQuestion(_ProfileQuestionId, _ProfileInstructions, options),
            new ScoreQuestion(_EffortQuestionId, _EffortInstructions, _effortLevels)
        ];

        var budget = JevLimits.MaxStateAndQuestionBytes - questions.Max(JevLimits.QuestionBytes);

        return new JevRequest(BuildState(input.Request, budget), questions);
    }

    public override ChildRouteOpinion Fallback(SubagentRouteInput input)
    {
        return new ChildRouteOpinion();
    }

    public override JevInterpretation<ChildRouteOpinion>? Interpret(SubagentRouteInput input, JevResult result)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(result);

        if (result.Answers == null
            || !result.Answers.TryGetValue(_ProfileQuestionId, out var profile) || profile == null
            || !result.Answers.TryGetValue(_EffortQuestionId, out var effort) || effort == null
            || profile.Confidence is not { } profileConfidence || double.IsNaN(profileConfidence)
            || effort.Confidence is not { } effortConfidence || double.IsNaN(effortConfidence)
            || effort.Score is not { } score || double.IsNaN(score)
            || profile.Choice is not { } choice
            || !input.Candidates.Any(c => string.Equals(c.Name, choice, StringComparison.Ordinal)))
        {
            return null;
        }

        // A profile with no default effort (e.g. a non-reasoning model) gets no effort opinion, so no reasoning_effort is sent.
        var chosen = input.Candidates.First(c => string.Equals(c.Name, choice, StringComparison.Ordinal));
        var effortOpinion = chosen.DefaultEffort is null ? null : EffortFor(score);

        return new JevInterpretation<ChildRouteOpinion>(
            new ChildRouteOpinion(choice, effortOpinion), Math.Min(profileConfidence, effortConfidence));
    }

    /// <summary>Maps Jev's 0-based, probability-weighted level index to an effort: round half up, clamped to the scale.</summary>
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
        var task = JevText.Collapse(request.Prompt);

        string Serialize(string t)
        {
            return JsonSerializer.Serialize(new State(t, request.AgentType, request.ParentProfile), JevWire.Options);
        }

        bool Fits(string state)
        {
            return JevText.FitsUtf8(state, budgetBytes);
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

    private sealed record State(
        [property: JsonPropertyName("task")]
        string Task,
        [property: JsonPropertyName("agentType")]
        string? AgentType,
        [property: JsonPropertyName("parentProfile")]
        string ParentProfile);
}

/// <summary>
///     <see cref="IChildRouter" /> backed by the <c>subagent.route</c> Jev decision. With no candidate profiles, or a single
///     candidate with no default effort (nothing to choose), it returns an empty opinion without asking Jev or logging;
///     otherwise it makes exactly one fail-open decision.
/// </summary>
public sealed class JevChildRouter : IChildRouter
{
    private readonly JevDecisions _decisions;
    private readonly Func<Profile, bool>? _isUsable;
    private readonly SubagentRoutePoint _point = new();
    private readonly Settings _settings;

    /// <param name="isUsable">
    ///     Whether a resolved profile can be used right now; a profile it rejects is no candidate.
    ///     The REPL passes its ChatGPT sign-in check. Null accepts every resolved profile. It is never called while
    ///     <c>subagent.route</c> is disabled.
    /// </param>
    public JevChildRouter(JevDecisions decisions, Settings settings, Func<Profile, bool>? isUsable = null)
    {
        _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _isUsable = isUsable;
    }

    public async ValueTask<ChildRouteOpinion> RouteAsync(ChildRouteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The usability check reads credential files, so it runs only when Jev can be asked. While the point is
        // disabled the candidates are computed without it, which keeps the disabled fallback and its log line as they are.
        var candidates = SubagentRoutePoint.Candidates(_settings, _decisions.EnabledFor(_point) ? _isUsable : null);
        if (candidates.Count == 0 || (candidates.Count == 1 && string.IsNullOrWhiteSpace(candidates[0].DefaultEffort)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            return new ChildRouteOpinion();
        }

        var decision = await _decisions.RunAsync(_point, new SubagentRouteInput(request, candidates), cancellationToken)
            ;

        return decision.Value ?? new ChildRouteOpinion();
    }
}
