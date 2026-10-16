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
///     The routing seam for delegated tasks: the Jev-backed <see cref="JevChildRouter" /> (<c>subagent.route</c>).
/// </summary>
public interface IChildRouter
{
    ValueTask<ChildRouteOpinion> RouteAsync(ChildRouteRequest request, CancellationToken cancellationToken);
}

public sealed record ChildProfileResolution(string ProfileName, Profile Profile, string ProfileSource, string EffortSource);

/// <summary>
///     Resolves profile and effort without changing configured or current profiles. Call and type effort win regardless of
///     the model source; route effort applies only to the routed profile.
/// </summary>
public static class ChildProfileResolver
{
    /// <summary>Where a child's profile or effort came from; its lowercase name is the reported source.</summary>
    private enum Source
    {
        Call,
        Type,
        Route,
        Parent,
        Profile
    }

    public static ChildProfileResolution Resolve(
        Settings settings,
        string parentName,
        Profile parentProfile,
        string? callModel,
        string? callEffort,
        AgentTypeDefinition? type,
        ChildRouteOpinion route)
    {
        if (callEffort is not null && string.IsNullOrWhiteSpace(callEffort))
        {
            throw new ArgumentException("Agent effort must be a nonempty string", nameof(callEffort));
        }

        var model = callModel ?? type?.Model ?? route.Model;
        var profileSource = ModelSource(callModel, type, route);

        var profileName = model is null
            ? parentName
            : settings.Profiles?.Keys.FirstOrDefault(k => string.Equals(k, model, StringComparison.OrdinalIgnoreCase)) ?? model;

        var profile = model is null ? parentProfile : ProfileResolver.ResolveProfile(settings, profileName);

        // Route effort belongs to the routed profile: a call-, type- or parent-sourced profile ignores it.
        var routeEffort = profileSource == Source.Route ? route.Effort : null;
        var effort = callEffort ?? type?.Effort ?? routeEffort ?? profile.ReasoningEffort;
        var effortSource = EffortSource(callEffort, type, routeEffort);

        // Child selection owns these wire fields, even when the profile's default effort is null.
        // Other extras retain their existing provider behavior; the original dictionary stays untouched.
        var extras = profile.Extras is null ? null : new Dictionary<string, object?>(profile.Extras, StringComparer.Ordinal);
        extras?.Remove("model");
        extras?.Remove("reasoning_effort");

        return new ChildProfileResolution(
            profileName,
            profile with { ReasoningEffort = effort, Extras = extras },
            Name(profileSource),
            Name(effortSource));
    }

    private static Source ModelSource(string? callModel, AgentTypeDefinition? type, ChildRouteOpinion route)
    {
        if (callModel is not null)
        {
            return Source.Call;
        }

        if (type?.Model is not null)
        {
            return Source.Type;
        }

        return route.Model is not null ? Source.Route : Source.Parent;
    }

    private static Source EffortSource(string? callEffort, AgentTypeDefinition? type, string? routeEffort)
    {
        if (callEffort is not null)
        {
            return Source.Call;
        }

        if (type?.Effort is not null)
        {
            return Source.Type;
        }

        return routeEffort is not null ? Source.Route : Source.Profile;
    }

    private static string Name(Source source)
    {
        return source switch
        {
            Source.Call => "call",
            Source.Type => "type",
            Source.Route => "route",
            Source.Parent => "parent",
            Source.Profile => "profile",
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
    }
}