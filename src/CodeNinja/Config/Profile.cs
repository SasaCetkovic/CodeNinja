using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     One element of the <c>profiles</c> array. <c>Name</c> is unique ignoring case within a settings file, and lookups
///     ignore case. <c>Type</c> is <see cref="MainType" /> (any session) or <see cref="SubType" /> (sub-agents only).
///     <c>Provider</c> names a harness CLI (<see cref="HarnessProviders" />) or a provider definition under
///     <c>providers.&lt;name&gt;</c> (<see cref="ProviderDefinition" />), which must exist once the layers are merged.
///     <c>Model</c> is the wire model id (a harness's own model, <c>provider/model</c> for opencode); <c>Effort</c> lists the available
///     reasoning levels separated by <c>|</c>. Only <c>EffectiveEffort</c> is sent. <c>Cost</c> is one of <see cref="CostClasses" />, and <c>Cost</c> and
///     <c>Description</c> are decision data for <c>subagent.route</c>, never sent to a provider; null means unknown.
///     <c>Endpoint</c>, <c>ApiKey</c>, <c>Protocol</c> and <c>Auth</c> are no profile keys: they are runtime values that
///     <see cref="ProfileResolver" /> fills from the provider definition (a value already set, as in code, is kept), and
///     they are never read from or written to a settings file. <c>Protocol</c> is one of <see cref="Protocols" />, matched
///     ignoring case and not trimmed; a blank one means <see cref="ChatCompletionsProtocol" />. <c>Auth</c>
///     <see cref="ProviderDefinition.ChatGptAuth" /> signs requests with the ChatGPT sign-in instead of a key.
///     <c>ContextWindow</c> (<c>contextWindow</c>) is the model's context window in tokens, a positive integer; it is
///     display-only (<c>/context</c>, the context meter and its warning) and never sent. Null means the profile has none, so
///     fills are shown without percentages. A higher settings layer's profile replaces a same-named lower one as a whole,
///     so an override without <c>contextWindow</c> has none.
///     <c>LoopLimit</c> (<c>loopLimit</c>) is a positive integer: once the model has made the same tool call (same tool, same
///     arguments) that many times in a row within one turn, each further identical call is not run and its result tells the
///     model to change approach. Null means calls are never stopped.
/// </summary>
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
    string? Auth = null)
{
    /// <summary>The <c>type</c> of a profile any session may run on.</summary>
    public const string MainType = "main";

    /// <summary>The <c>type</c> of a profile only sub-agents run on; every harness profile has it.</summary>
    public const string SubType = "sub";

    /// <summary>
    ///     The <c>protocol</c> value that selects the Chat Completions client, and the protocol of a profile whose
    ///     <c>protocol</c> is missing or blank; it is matched ignoring case.
    /// </summary>
    public const string ChatCompletionsProtocol = "chat-completions";

    /// <summary>The <c>protocol</c> value that selects the Responses protocol client; it is matched ignoring case.</summary>
    public const string ResponsesProtocol = "responses";

    /// <summary>The <c>protocol</c> value that selects the Anthropic Messages client; it is matched ignoring case.</summary>
    public const string AnthropicProtocol = "anthropic";

    /// <summary>The <c>type</c> values, matched exactly.</summary>
    public static readonly IReadOnlyList<string> Types = [MainType, SubType];

    /// <summary>
    ///     The <c>cost</c> classes, matched exactly. They are relative; <c>subscription</c> is a flat-rate plan with usage
    ///     limits, not free.
    /// </summary>
    public static readonly IReadOnlyList<string> CostClasses = ["subscription", "economy", "standard", "premium"];

    /// <summary>
    ///     The <c>protocol</c> values a settings file accepts besides a blank one, matched ignoring case. The settings
    ///     validator and its error message read this list, so a new protocol is one value here, one client class and its
    ///     branch in <c>Repl.CreateDefaultClient</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> Protocols = [ChatCompletionsProtocol, ResponsesProtocol, AnthropicProtocol];

    /// <summary>The available levels when a profile does not specify its own.</summary>
    public static readonly IReadOnlyList<string> DefaultEffortOptions = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>Profile-specific spellings, in declaration order. An opencode variant requires a model.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> EffortOptions => Provider == HarnessProviders.Opencode && Model is null
        ? []
        : Effort?.Split('|', StringSplitOptions.TrimEntries) ?? DefaultEffortOptions;

    /// <summary>
    ///     The single value for the wire or CLI. Without a selection, keep the first explicitly listed level (including
    ///     existing single-value profiles), or leave the provider's default alone when the list was omitted.
    /// </summary>
    [JsonIgnore]
    public string? EffectiveEffort
    {
        get => field ?? (string.IsNullOrWhiteSpace(Effort) ? null : EffortOptions.FirstOrDefault());
        internal init;
    }

    /// <summary>Match a preference case-insensitively but send the spelling declared by the profile.</summary>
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

    /// <summary>Whether the profile only runs sub-agents (<c>type: "sub"</c>).</summary>
    [JsonIgnore]
    public bool IsSub => Type == SubType;

    /// <summary>Whether a harness CLI runs the profile's child (<see cref="HarnessProviders" />).</summary>
    [JsonIgnore]
    public bool IsHarness => HarnessProviders.IsHarness(Provider);
}
