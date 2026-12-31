using System.Text.Json;

namespace CodeNinja.Agents;

public sealed record ChildRouteOpinion(string? Model = null);

public sealed record ChildRouteRequest(
    string Prompt,
    string? AgentType,
    string ParentProfile,
    bool Fork = false,
    bool ScopedEdit = false,
    bool TypeTools = false)
{
    // External CLIs can't inherit history and their tools bypass our write gate.
    // Only Claude can enforce a tool allow-list itself (--tools).
    public bool RulesOutHarness(string? provider)
    {
        return Fork || ScopedEdit || (TypeTools && provider != HarnessProviders.Claude);
    }
}

public interface IChildRouter
{
    ValueTask<ChildRouteOpinion> RouteAsync(ChildRouteRequest request, CancellationToken cancellationToken);
}

public sealed record ChildProfileResolution(string ProfileName, Profile Profile, string ProfileSource, string EffortSource);

public static class ChildProfileResolver
{
    private enum Source
    {
        Call,
        Type,
        Route,
        Parent,
        Session,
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

            // Resolution errors must not mask a provider denial.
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

        var child = profile with
        {
            EffectiveEffort = effort,
            Extras = profile.Extras is null ? null : new Dictionary<string, JsonElement>(profile.Extras, StringComparer.Ordinal)
        };
        if (child.Extras is { } extras)
        {
            extras.Remove("model");
            extras.Remove("reasoning_effort");
            MergeNestedEffort(child, extras);
        }

        return new ChildProfileResolution(profileName, child, Name(profileSource), Name(effortSource));
    }

    // Body extras replace entire objects. Keep sibling settings without overriding the child's effort,
    // including the profile's first level or the provider default when no level was selected.
    private static void MergeNestedEffort(Profile child, Dictionary<string, JsonElement> extras)
    {
        var field = string.Equals(child.Protocol, Profile.ResponsesProtocol, StringComparison.OrdinalIgnoreCase) ? "reasoning"
            : string.Equals(child.Protocol, Profile.AnthropicProtocol, StringComparison.OrdinalIgnoreCase) ? "output_config" : null;
        if (field is null || !extras.Remove(field, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var config = JsonValues.ToNode(value)!.AsObject();
        config.Remove("effort");
        if (config.Count == 0)
        {
            // No siblings to preserve: let the provider client build the field as usual.
            return;
        }

        if (child.EffectiveEffort is { } effort)
        {
            config["effort"] = effort;
        }

        extras[field] = JsonValues.FromNode(config);
    }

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
