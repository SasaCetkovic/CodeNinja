using CodeNinja.Decisions;

namespace CodeNinja.Agents;

public sealed class DecisionChildRouter : IChildRouter
{
    private readonly IDecisionRunner _decisions;
    private readonly Func<Profile, bool>? _isUsable;
    private readonly SubagentRoutePoint _point = new();
    private readonly Settings _settings;

    public DecisionChildRouter(IDecisionRunner decisions, Settings settings, Func<Profile, bool>? isUsable = null)
    {
        _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _isUsable = isUsable;
    }

    public async ValueTask<ChildRouteOpinion> RouteAsync(ChildRouteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Disabled routing still needs candidates for fallback logging, but shouldn't read credentials or PATH.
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
