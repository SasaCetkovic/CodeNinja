using CodeNinja.Config;
using CodeNinja.Jev;

namespace CodeNinja.Agents;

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
