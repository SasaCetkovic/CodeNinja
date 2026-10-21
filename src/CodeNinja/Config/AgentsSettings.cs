using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of sub-agents (<c>agents.*</c>). <c>Runners</c> (<c>agents.runners</c>) forces agent types onto a
///     runtime: a key is an agent type name, matched exactly and case-sensitively, or <see cref="AllTypes" />, and a value is
///     one of <see cref="RunnerValues" />, matched exactly. A type runs on its own name's entry, else the
///     <see cref="AllTypes" /> entry, else its own <c>runner</c>, else as a CodeNinja child; a call without
///     <c>subagent_type</c> runs on the <see cref="AllTypes" /> entry, else as a CodeNinja child. Layers merge entry by
///     entry, a higher layer's entry for the same name winning. <c>Routing</c> (<c>agents.routing</c>) is the
///     sub-agent routing policy and its hard restrictions (<see cref="RoutingSettings" />).
/// </summary>
public record AgentsSettings(
    [property: JsonPropertyName("runners")] Dictionary<string, string>? Runners = null,
    [property: JsonPropertyName("routing")] RoutingSettings? Routing = null)
{
    /// <summary>The <c>agents.runners</c> key that applies to every agent type and to calls without a type.</summary>
    public const string AllTypes = "*";

    /// <summary>The <c>agents.runners</c> value that runs a CodeNinja child instead of an external CLI.</summary>
    public const string CodeNinjaRunner = "codeninja";

    /// <summary>
    ///     The values <c>agents.runners</c> accepts: the external runners <c>claude</c>, <c>agy</c>, <c>codex</c> and
    ///     <c>opencode</c> (the harness providers, <see cref="KnownProviders.Harnesses" />, since Config may not reference
    ///     Agents) and <see cref="CodeNinjaRunner" />.
    /// </summary>
    public static readonly IReadOnlyList<string> RunnerValues = [.. KnownProviders.Harnesses, CodeNinjaRunner];
}

/// <summary>
///     <c>agents.routing</c>: <c>Policy</c> (<c>agents.routing.policy</c>), one of <see cref="Policies" /> matched exactly
///     (<see cref="DefaultPolicy" /> when unset), is the preference <c>subagent.route</c> picks a child profile under; a
///     higher layer's value wins. <c>DeniedProviders</c> (<c>agents.routing.deniedProviders</c>) are provider names, matched
///     exactly, that no child may run on, whether the call, its type, the route or the parent fallback chose the profile.
///     The lists of every layer are joined, so a project cannot remove a user entry.
/// </summary>
public record RoutingSettings(
    [property: JsonPropertyName("policy")] string? Policy = null,
    [property: JsonPropertyName("deniedProviders")] IReadOnlyList<string>? DeniedProviders = null)
{
    public const string Economy = "economy";
    public const string Balanced = "balanced";
    public const string QualityFirst = "quality-first";
    public const string LatencyFirst = "latency-first";

    /// <summary>The policy when no layer sets one.</summary>
    public const string DefaultPolicy = Balanced;

    /// <summary>The <c>agents.routing.policy</c> values, matched exactly.</summary>
    public static readonly IReadOnlyList<string> Policies = [Economy, Balanced, QualityFirst, LatencyFirst];

    /// <summary>The effective policy of <paramref name="settings" />.</summary>
    public static string PolicyOf(Settings settings)
    {
        return settings.Agents?.Routing?.Policy ?? DefaultPolicy;
    }

    /// <summary>Whether <paramref name="settings" /> deny <paramref name="provider" />, matched exactly.</summary>
    public static bool IsDenied(Settings settings, string? provider)
    {
        return provider is not null && settings.Agents?.Routing?.DeniedProviders?.Contains(provider, StringComparer.Ordinal) == true;
    }
}
