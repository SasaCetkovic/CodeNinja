using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record AgentsSettings(
    [property: JsonPropertyName("runners")] Dictionary<string, string>? Runners = null,
    [property: JsonPropertyName("routing")] RoutingSettings? Routing = null,
    [property: JsonPropertyName("claude")] ClaudeRunnerSettings? Claude = null,
    [property: JsonPropertyName("questions")] QuestionSettings? Questions = null)
{
    public const string AllTypes = "*";

    public const string CodeNinjaRunner = "codeninja";

    public static readonly IReadOnlyList<string> RunnerValues = [.. HarnessProviders.Names, CodeNinjaRunner];
}

// Merge denied providers across layers so a project cannot lift a user's restrictions.
public record RoutingSettings(
    [property: JsonPropertyName("policy")] string? Policy = null,
    [property: JsonPropertyName("deniedProviders")] IReadOnlyList<string>? DeniedProviders = null)
{
    public const string Economy = "economy";
    public const string Balanced = "balanced";
    public const string QualityFirst = "quality-first";
    public const string LatencyFirst = "latency-first";

    public const string DefaultPolicy = Balanced;

    public static readonly IReadOnlyList<string> Policies = [Economy, Balanced, QualityFirst, LatencyFirst];

    public static string PolicyOf(Settings settings)
    {
        return settings.Agents?.Routing?.Policy ?? DefaultPolicy;
    }

    public static bool IsDenied(Settings settings, string? provider)
    {
        return provider is not null && settings.Agents?.Routing?.DeniedProviders?.Contains(provider, StringComparer.Ordinal) == true;
    }
}

public record ClaudeRunnerSettings(
    [property: JsonPropertyName("interactive")]
    bool? Interactive = null,
    [property: JsonPropertyName("idleMinutes")]
    int? IdleMinutes = null)
{
    public const bool DefaultInteractive = false;

    public const int DefaultIdleMinutes = 30;

    [JsonIgnore]
    public bool EffectiveInteractive => Interactive ?? DefaultInteractive;

    [JsonIgnore]
    public int EffectiveIdleMinutes => IdleMinutes ?? DefaultIdleMinutes;
}

public record QuestionSettings(
    [property: JsonPropertyName("timeoutMinutes")]
    int? TimeoutMinutes = null,
    [property: JsonPropertyName("maxPerWindow")]
    int? MaxPerWindow = null)
{
    public const int DefaultTimeoutMinutes = 7;

    public const int DefaultMaxPerWindow = 3;

    [JsonIgnore]
    public int EffectiveTimeoutMinutes => TimeoutMinutes ?? DefaultTimeoutMinutes;

    [JsonIgnore]
    public int EffectiveMaxPerWindow => MaxPerWindow ?? DefaultMaxPerWindow;
}
