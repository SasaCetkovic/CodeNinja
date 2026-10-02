using CodeNinja.Config;

namespace CodeNinja.Agents;

/// <summary>Independent advisory opinions; null means the router has no opinion for that field.</summary>
public sealed record ChildRouteOpinion(string? Model = null, string? Effort = null);

public sealed record ChildRouteRequest(string Prompt, string? AgentType, string ParentProfile);

/// <summary>
/// The routing seam for delegated tasks. Production uses the Jev-backed <see cref="JevChildRouter"/>
/// (<c>subagent.route</c>); <see cref="NoOpChildRouter"/> is the no-opinion router.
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

/// <summary>Resolves profile and effort independently without changing configured or current profiles.</summary>
public static class ChildProfileResolver
{
    public static ChildProfileResolution Resolve(Settings settings, string parentName, Profile parentProfile,
        string? callModel, string? callEffort, AgentTypeDefinition? type, ChildRouteOpinion route)
    {
        if (callEffort is not null && string.IsNullOrWhiteSpace(callEffort))
            throw new ArgumentException("Agent effort must be a nonempty string", nameof(callEffort));
        string? model = callModel ?? type?.Model ?? route.Model;
        string profileSource = callModel is not null ? "call" : type?.Model is not null ? "type"
            : route.Model is not null ? "route" : "parent";
        string profileName = model is null ? parentName
            : settings.Profiles?.Keys.FirstOrDefault(k => string.Equals(k, model, StringComparison.OrdinalIgnoreCase)) ?? model;
        Profile profile = model is null ? parentProfile : ProfileResolver.ResolveProfile(settings, profileName);
        string? effort = callEffort ?? type?.Effort ?? route.Effort ?? profile.ReasoningEffort;
        string effortSource = callEffort is not null ? "call" : type?.Effort is not null ? "type"
            : route.Effort is not null ? "route" : "profile";
        // Child selection owns these wire fields, even when the profile's default effort is null.
        // Other extras retain their existing provider behavior; the original dictionary stays untouched.
        Dictionary<string, object?>? extras = profile.Extras is null ? null : new(profile.Extras, StringComparer.Ordinal);
        extras?.Remove("model");
        extras?.Remove("reasoning_effort");
        return new(profileName, profile with { ReasoningEffort = effort, Extras = extras }, profileSource, effortSource);
    }
}
