using System.Text.Json;

namespace CodeNinja.Agents;

/// <summary>
///     The router's advisory opinion: the profile it picked, or null for no opinion. The router never picks an effort.
/// </summary>
public sealed record ChildRouteOpinion(string? Model = null);

/// <summary>
///     What a delegated task is routed by: its prompt, its agent type, the parent's profile name, and whether the call forks
///     the parent's history (<paramref name="Fork" />) or has a write scope in edit mode (<paramref name="ScopedEdit" />),
///     which no harness profile can serve, since its CLI's own tools bypass the mode gate, or has a type that sets a
///     <c>tools</c> allow-list (<paramref name="TypeTools" />), which only a <c>claude</c> one serves, since that CLI
///     applies the list itself (<c>--tools</c>).
/// </summary>
public sealed record ChildRouteRequest(
    string Prompt,
    string? AgentType,
    string ParentProfile,
    bool Fork = false,
    bool ScopedEdit = false,
    bool TypeTools = false)
{
    /// <summary>
    ///     Whether a harness profile on <paramref name="provider" /> cannot serve the call: it forks, enforces a write scope,
    ///     or limits the tools and the provider is not <c>claude</c>.
    /// </summary>
    public bool RulesOutHarness(string? provider)
    {
        return Fork || ScopedEdit || (TypeTools && provider != HarnessProviders.Claude);
    }
}

/// <summary>
///     The routing seam for delegated tasks: the decision-backed <see cref="DecisionChildRouter" /> (<c>subagent.route</c>).
/// </summary>
public interface IChildRouter
{
    ValueTask<ChildRouteOpinion> RouteAsync(ChildRouteRequest request, CancellationToken cancellationToken);
}

public sealed record ChildProfileResolution(string ProfileName, Profile Profile, string ProfileSource, string EffortSource);

/// <summary>
///     Resolves a child's profile and effort without changing configured or current profiles. The profile is the call's
///     <c>model</c>, else the type's, else the route's pick, else the parent's profile. The call's effort overrides the
///     type's; the chosen profile must offer the requested level. With neither, the session preference applies if available,
///     otherwise the profile's default. A profile whose provider <c>agents.routing.deniedProviders</c> denies is refused
///     on every path with <see cref="ProfileNotPermittedException" />, and never replaced by another one.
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
        Session,
        Profile
    }

    /// <exception cref="ArgumentException">The call supplies a blank effort.</exception>
    /// <exception cref="KeyNotFoundException">The call, type or route names no configured profile.</exception>
    /// <exception cref="ProfileNotPermittedException">
    ///     The chosen profile's provider is denied or the profile does not offer the effort requested by the call or type.
    /// </exception>
    /// <exception cref="UnsetEnvironmentVariableException">The chosen profile references an unset variable.</exception>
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

        string profileName;
        Profile profile;
        if (model is null)
        {
            profileName = parentName;
            profile = parentProfile;
            if (RoutingSettings.IsDenied(settings, profile.Provider))
            {
                // The permitted profiles are listed, so the model can name one.
                var permitted = (settings.Profiles ?? []).Where(p => !RoutingSettings.IsDenied(settings, p.Provider)).Select(p => DisplayText.Safe(p.Name)).ToList();
                throw new ProfileNotPermittedException(
                    $"no permitted profile for the sub-agent: the parent's profile '{DisplayText.Safe(profileName)}' uses provider " +
                    $"'{DisplayText.Safe(profile.Provider ?? "")}', which agents.routing.deniedProviders denies; name a permitted profile with model" +
                    (permitted.Count == 0 ? "" : ": " + string.Join(", ", permitted)));
            }
        }
        else
        {
            var configured = ProfileResolver.Find(settings, model)
                             ?? throw new KeyNotFoundException($"Profile '{DisplayText.Safe(model)}' not found in settings.");
            profileName = configured.Name;

            // Checked before the profile resolves, so a denied profile is refused for that even when it would not resolve.
            if (RoutingSettings.IsDenied(settings, configured.Provider))
            {
                throw new ProfileNotPermittedException(DeniedText(configured));
            }

            profile = ProfileResolver.ResolveProfile(settings, configured);
        }

        var effort = profile.MatchEffort(settings.Effort);
        var effortSource = effort is null ? Source.Profile : Source.Session;
        if ((callEffort ?? type?.Effort) is { } requested)
        {
            effort = profile.MatchEffort(requested) ?? throw new ProfileNotPermittedException(profile.UnsupportedEffort(requested));
            effortSource = callEffort is not null ? Source.Call : Source.Type;
        }

        // Child selection owns these wire fields, even when the profile's effort is null.
        // Other extras retain their existing provider behavior; the original dictionary stays untouched.
        var extras = profile.Extras is null ? null : new Dictionary<string, JsonElement>(profile.Extras, StringComparer.Ordinal);
        extras?.Remove("model");
        extras?.Remove("reasoning_effort");

        return new ChildProfileResolution(
            profileName,
            profile with { EffectiveEffort = effort, Extras = extras },
            Name(profileSource),
            Name(effortSource));
    }

    /// <summary>The refusal of an explicitly chosen <paramref name="profile" /> whose provider is denied.</summary>
    public static string DeniedText(Profile profile)
    {
        return $"profile '{DisplayText.Safe(profile.Name)}' uses provider '{DisplayText.Safe(profile.Provider ?? "")}', " +
               "which agents.routing.deniedProviders denies";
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

    private static string Name(Source source)
    {
        return source switch
        {
            Source.Session => "session",
            Source.Call => "call",
            Source.Type => "type",
            Source.Route => "route",
            Source.Parent => "parent",
            Source.Profile => "profile",
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
    }
}
