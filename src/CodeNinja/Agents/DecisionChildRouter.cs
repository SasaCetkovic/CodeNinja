using CodeNinja.Decisions;

namespace CodeNinja.Agents;

/// <summary>
///     <see cref="IChildRouter" /> backed by the <c>subagent.route</c> decision. With fewer than two candidate profiles
///     there is nothing to choose: it returns an empty opinion without asking the engine or logging; otherwise it makes
///     exactly one fail-open decision under <c>agents.routing.policy</c>.
/// </summary>
public sealed class DecisionChildRouter : IChildRouter
{
    private readonly IDecisionRunner _decisions;
    private readonly Func<Profile, bool>? _isUsable;
    private readonly SubagentRoutePoint _point = new();
    private readonly Settings _settings;

    /// <param name="isUsable">
    ///     Whether a resolved profile can be used right now; a profile it rejects is no candidate.
    ///     The REPL passes its ChatGPT sign-in check and, for a harness profile, whether its CLI is on PATH. Null accepts
    ///     every resolved profile. It is never called while <c>subagent.route</c> is disabled.
    /// </param>
    public DecisionChildRouter(IDecisionRunner decisions, Settings settings, Func<Profile, bool>? isUsable = null)
    {
        _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _isUsable = isUsable;
    }

    public async ValueTask<ChildRouteOpinion> RouteAsync(ChildRouteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The usability check reads credential files and PATH, so it runs only when the engine can be asked. While the
        // point is disabled the candidates are computed without it, which keeps the disabled fallback and its log line as
        // they are.
        var candidates = SubagentRoutePoint.Candidates(_settings, request, _decisions.EnabledFor(_point) ? _isUsable : null);
        if (candidates.Count < 2)
        {
            cancellationToken.ThrowIfCancellationRequested();

            return new ChildRouteOpinion();
        }

        var input = new SubagentRouteInput(request, RoutingSettings.PolicyOf(_settings), candidates);
        var decision = await _decisions.RunAsync(_point, input, cancellationToken);

        return decision.Value ?? new ChildRouteOpinion();
    }
}
