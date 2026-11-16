using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Settings of sub-agents (<c>agents.*</c>). <c>Runners</c> (<c>agents.runners</c>) forces agent types onto a
///     runtime: a key is an agent type name, matched exactly and case-sensitively, or <see cref="AllTypes" />, and a value is
///     one of <see cref="RunnerValues" />, matched exactly. A type runs on its own name's entry, else the
///     <see cref="AllTypes" /> entry, else its own <c>runner</c>, else as a CodeNinja child; a call without
///     <c>subagent_type</c> runs on the <see cref="AllTypes" /> entry, else as a CodeNinja child. Layers merge entry by
///     entry, a higher layer's entry for the same name winning. <c>Routing</c> (<c>agents.routing</c>) is the
///     sub-agent routing policy and its hard restrictions (<see cref="RoutingSettings" />). <c>Claude</c>
///     (<c>agents.claude</c>) is how <c>claude</c> children run (<see cref="ClaudeRunnerSettings" />). <c>Questions</c>
///     (<c>agents.questions</c>) bounds the sub-agent questions put to the user (<see cref="QuestionSettings" />).
/// </summary>
public record AgentsSettings(
    [property: JsonPropertyName("runners")] Dictionary<string, string>? Runners = null,
    [property: JsonPropertyName("routing")] RoutingSettings? Routing = null,
    [property: JsonPropertyName("claude")] ClaudeRunnerSettings? Claude = null,
    [property: JsonPropertyName("questions")] QuestionSettings? Questions = null)
{
    /// <summary>The <c>agents.runners</c> key that applies to every agent type and to calls without a type.</summary>
    public const string AllTypes = "*";

    /// <summary>The <c>agents.runners</c> value that runs a CodeNinja child instead of an external CLI.</summary>
    public const string CodeNinjaRunner = "codeninja";

    /// <summary>
    ///     The values <c>agents.runners</c> accepts: the external runners <c>claude</c>, <c>agy</c>, <c>codex</c> and
    ///     <c>opencode</c> (the harness providers, <see cref="HarnessProviders.Names" />, since Config may not reference
    ///     Agents) and <see cref="CodeNinjaRunner" />.
    /// </summary>
    public static readonly IReadOnlyList<string> RunnerValues = [.. HarnessProviders.Names, CodeNinjaRunner];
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

/// <summary>
///     <c>agents.claude</c>, how every <c>claude</c> child runs (a <c>runner: claude</c> type, an <c>agents.runners</c>
///     entry or a claude harness profile). <c>Interactive</c> (<c>agents.claude.interactive</c>, <see cref="DefaultInteractive" />
///     when unset) runs each one as an interactive <c>claude</c> in its own tmux pane, a member of the session chat, when
///     the session is the interactive REPL with tmux panes, off Windows; otherwise as <c>claude -p</c>. <c>IdleMinutes</c>
///     (<c>agents.claude.idleMinutes</c>, a positive integer, <see cref="DefaultIdleMinutes" /> when unset) is how long such a
///     child may stay idle before its pane is closed. Both are read at startup; layers merge key by key, and project layers
///     may set them.
/// </summary>
public record ClaudeRunnerSettings(
    [property: JsonPropertyName("interactive")]
    bool? Interactive = null,
    [property: JsonPropertyName("idleMinutes")]
    int? IdleMinutes = null)
{
    /// <summary>Whether claude children run interactively when <c>agents.claude.interactive</c> is unset.</summary>
    public const bool DefaultInteractive = false;

    /// <summary>The idle minutes when <c>agents.claude.idleMinutes</c> is unset.</summary>
    public const int DefaultIdleMinutes = 30;

    /// <summary>The effective <c>agents.claude.interactive</c>.</summary>
    [JsonIgnore]
    public bool EffectiveInteractive => Interactive ?? DefaultInteractive;

    /// <summary>The effective <c>agents.claude.idleMinutes</c>.</summary>
    [JsonIgnore]
    public int EffectiveIdleMinutes => IdleMinutes ?? DefaultIdleMinutes;
}

/// <summary>
///     <c>agents.questions</c>, the bounds of a sub-agent question (<c>RequestInput</c>) put to the user in a question pane.
///     <c>TimeoutMinutes</c> (<c>agents.questions.timeoutMinutes</c>, a positive integer, <see cref="DefaultTimeoutMinutes" />
///     when unset) is how long the pane waits for an answer, counted from its opening and restarted by each line typed in
///     it; then the fork's recommended default stands, or the sub-agent decides itself. <c>MaxPerWindow</c>
///     (<c>agents.questions.maxPerWindow</c>, an integer from 0 to 1000, <see cref="DefaultMaxPerWindow" /> when unset) is how
///     many questions one chat window (each submitted prompt line, each operator post) may put to the user; over it, the
///     default stands without a pane. Both are read at startup; layers merge key by key, and project layers may set them.
/// </summary>
public record QuestionSettings(
    [property: JsonPropertyName("timeoutMinutes")]
    int? TimeoutMinutes = null,
    [property: JsonPropertyName("maxPerWindow")]
    int? MaxPerWindow = null)
{
    /// <summary>The minutes a question pane waits when <c>agents.questions.timeoutMinutes</c> is unset.</summary>
    public const int DefaultTimeoutMinutes = 7;

    /// <summary>The questions per chat window when <c>agents.questions.maxPerWindow</c> is unset.</summary>
    public const int DefaultMaxPerWindow = 3;

    /// <summary>The effective <c>agents.questions.timeoutMinutes</c>.</summary>
    [JsonIgnore]
    public int EffectiveTimeoutMinutes => TimeoutMinutes ?? DefaultTimeoutMinutes;

    /// <summary>The effective <c>agents.questions.maxPerWindow</c>.</summary>
    [JsonIgnore]
    public int EffectiveMaxPerWindow => MaxPerWindow ?? DefaultMaxPerWindow;
}
