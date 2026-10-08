using CodeNinja.Config;

namespace CodeNinja.Agents;

/// <summary>
///     Advisory opinions; null means the router has no opinion for that field. The effort opinion is computed for the
///     router's chosen profile, so it applies only when the child's profile came from this model opinion; when the call,
///     type or parent supplies the profile (even under the same name), the effort opinion is ignored.
/// </summary>
public sealed record ChildRouteOpinion(string? Model = null, string? Effort = null);

public sealed record ChildRouteRequest(string Prompt, string? AgentType, string ParentProfile);

/// <summary>
///     The routing seam for delegated tasks. Production uses the Jev-backed <see cref="JevChildRouter" />
///     (<c>subagent.route</c>); <see cref="NoOpChildRouter" /> is the no-opinion router.
/// </summary>
public interface IChildRouter
{
    ValueTask<ChildRouteOpinion> RouteAsync(ChildRouteRequest request, CancellationToken cancellationToken);
}

public sealed class NoOpChildRouter : IChildRouter
{
    public static NoOpChildRouter Instance { get; } = new();

    public ValueTask<ChildRouteOpinion> RouteAsync(ChildRouteRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return ValueTask.FromResult(new ChildRouteOpinion());
    }
}

public sealed record ChildProfileResolution(string ProfileName, Profile Profile, string ProfileSource, string EffortSource);

/// <summary>
///     Resolves profile and effort without changing configured or current profiles. Call and type effort win regardless of
///     the model source; route effort applies only to the routed profile.
/// </summary>
public static class ChildProfileResolver
{
    public static ChildProfileResolution Resolve(Settings settings, string parentName, Profile parentProfile,
        string? callModel, string? callEffort, AgentTypeDefinition? type, ChildRouteOpinion route)
    {
        if (callEffort is not null && string.IsNullOrWhiteSpace(callEffort))
            throw new ArgumentException("Agent effort must be a nonempty string", nameof(callEffort));

        var model = callModel ?? type?.Model ?? route.Model;
        var profileSource = callModel is not null ? "call"
            : type?.Model is not null ? "type"
            : route.Model is not null ? "route" : "parent";

        var profileName = model is null
            ? parentName
            : settings.Profiles?.Keys.FirstOrDefault(k => string.Equals(k, model, StringComparison.OrdinalIgnoreCase)) ?? model;

        var profile = model is null ? parentProfile : ProfileResolver.ResolveProfile(settings, profileName);

        // Route effort belongs to the routed profile: a call-, type- or parent-sourced profile ignores it (DW-79).
        var routeEffort = profileSource == "route" ? route.Effort : null;
        var effort = callEffort ?? type?.Effort ?? routeEffort ?? profile.ReasoningEffort;
        var effortSource = callEffort is not null ? "call"
            : type?.Effort is not null ? "type"
            : routeEffort is not null ? "route" : "profile";

        // Child selection owns these wire fields, even when the profile's default effort is null.
        // Other extras retain their existing provider behavior; the original dictionary stays untouched.
        Dictionary<string, object?>? extras = profile.Extras is null ? null : new Dictionary<string, object?>(profile.Extras, StringComparer.Ordinal);
        extras?.Remove("model");
        extras?.Remove("reasoning_effort");

        return new ChildProfileResolution(profileName, profile with { ReasoningEffort = effort, Extras = extras }, profileSource, effortSource);
    }
}