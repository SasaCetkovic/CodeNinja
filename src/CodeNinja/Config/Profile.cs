using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// ProfileResolver fills connection details at runtime. Never persist provider credentials in a profile.
public record Profile(
    [property: JsonPropertyName("name")]
    string Name = "",
    [property: JsonPropertyName("type")]
    string Type = Profile.MainType,
    [property: JsonPropertyName("provider")]
    string? Provider = null,
    [property: JsonPropertyName("model")]
    string? Model = null,
    [property: JsonPropertyName("effort")]
    string? Effort = null,
    // Cost and Description are routing hints and must not go to the provider.
    [property: JsonPropertyName("cost")]
    string? Cost = null,
    [property: JsonPropertyName("description")]
    string? Description = null,
    [property: JsonIgnore]
    string? Endpoint = null,
    [property: JsonIgnore]
    string? ApiKey = null,
    [property: JsonIgnore]
    string? Protocol = null,
    [property: JsonPropertyName("sampling")]
    SamplingSettings? Sampling = null,
    [property: JsonPropertyName("promptVariant")]
    string? PromptVariant = null,
    [property: JsonPropertyName("editFormat")]
    string? EditFormat = null,
    [property: JsonPropertyName("extras")]
    Dictionary<string, JsonElement>? Extras = null,
    [property: JsonPropertyName("contextWindow")]
    int? ContextWindow = null,
    [property: JsonPropertyName("loopLimit")]
    int? LoopLimit = null,
    [property: JsonIgnore]
    string? Auth = null,
    [property: JsonPropertyName("pricing")]
    ApiPricing? Pricing = null)
{
    public const string MainType = "main";

    public const string SubType = "sub";

    public const string ChatCompletionsProtocol = "chat-completions";

    public const string ResponsesProtocol = "responses";

    public const string AnthropicProtocol = "anthropic";

    public static readonly IReadOnlyList<string> Types = [MainType, SubType];

    // Subscriptions still have usage limits, so routing must not treat them as free.
    public static readonly IReadOnlyList<string> CostClasses = ["subscription", "economy", "standard", "premium"];

    public static readonly IReadOnlyList<string> Protocols = [ChatCompletionsProtocol, ResponsesProtocol, AnthropicProtocol];

    public static readonly IReadOnlyList<string> DefaultEffortOptions = ["low", "medium", "high", "xhigh", "max"];

    // An opencode variant requires a model.
    [JsonIgnore]
    public IReadOnlyList<string> EffortOptions => Provider == HarnessProviders.Opencode && Model is null
        ? []
        : Effort?.Split('|', StringSplitOptions.TrimEntries) ?? DefaultEffortOptions;

    // An omitted list must preserve the provider's default, even when the UI offers default options.
    [JsonIgnore]
    public string? EffectiveEffort
    {
        get => field ?? (string.IsNullOrWhiteSpace(Effort) ? null : EffortOptions.FirstOrDefault());
        internal init;
    }

    public string? MatchEffort(string? preference)
    {
        var level = preference?.Trim();
        return level is null ? null : EffortOptions.FirstOrDefault(option => string.Equals(option, level, StringComparison.OrdinalIgnoreCase));
    }

    public string UnsupportedEffort(string level)
    {
        var options = EffortOptions.Count == 0 ? "none (a model is required)" : string.Join(", ", EffortOptions);
        return DisplayText.Safe($"Unsupported effort '{level}' for profile '{Name}'. Available efforts: {options}.");
    }

    [JsonIgnore]
    public bool IsSub => Type == SubType;

    [JsonIgnore]
    public bool IsHarness => HarnessProviders.IsHarness(Provider);
}
