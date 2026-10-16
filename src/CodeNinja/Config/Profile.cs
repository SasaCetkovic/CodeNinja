using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Model profile definition. <c>ContextWindow</c> (<c>contextWindow</c>) is the model's context window in
///     tokens, a positive integer; it is display-only (<c>/context</c>, the context meter and its warning) and never sent.
///     Null means the profile has none, so fills are shown without percentages. A settings profile replaces a built-in one
///     as a whole, so an override without <c>contextWindow</c> has none.
///     <c>Protocol</c> is one of <see cref="Protocols" />, matched ignoring case and not trimmed:
///     <see cref="ChatCompletionsProtocol" /> selects the Chat Completions client, <see cref="ResponsesProtocol" /> the
///     Responses protocol client and <see cref="AnthropicProtocol" /> the Anthropic Messages client. A missing, empty or
///     whitespace-only value means <see cref="ChatCompletionsProtocol" />; any other value fails at settings load.
///     <c>provider.auth: "chatgpt"</c> (<see cref="ProviderSettings.ChatGptAuth" />) signs each request with the ChatGPT
///     sign-in instead of an API key; it needs <c>protocol: "responses"</c> and no <c>apiKey</c>.
///     <c>LoopLimit</c> (<c>loopLimit</c>) is a positive integer: once the model has made the same tool call (same tool, same
///     arguments) that many times in a row within one turn, each further identical call is not run and its result tells the
///     model to change approach. Null means calls are never stopped.
/// </summary>
public record Profile(
    [property: JsonPropertyName("modelId")]
    string? ModelId = null,
    [property: JsonPropertyName("provider")]
    ProviderSettings? Provider = null,
    [property: JsonPropertyName("protocol")]
    string Protocol = Profile.ChatCompletionsProtocol,
    [property: JsonPropertyName("sampling")]
    SamplingSettings? Sampling = null,
    [property: JsonPropertyName("reasoningEffort")]
    string? ReasoningEffort = null,
    [property: JsonPropertyName("promptVariant")]
    string? PromptVariant = null,
    [property: JsonPropertyName("editFormat")]
    string? EditFormat = null,
    [property: JsonPropertyName("extras")]
    Dictionary<string, object?>? Extras = null,
    [property: JsonPropertyName("apiKey")]
    string? ApiKey = null,
    [property: JsonPropertyName("contextWindow")]
    int? ContextWindow = null,
    [property: JsonPropertyName("loopLimit")]
    int? LoopLimit = null)
{
    /// <summary>
    ///     The <c>protocol</c> value that selects the Chat Completions client, and the protocol of a profile whose
    ///     <c>protocol</c> is missing or blank; it is matched ignoring case.
    /// </summary>
    public const string ChatCompletionsProtocol = "chat-completions";

    /// <summary>The <c>protocol</c> value that selects the Responses protocol client; it is matched ignoring case.</summary>
    public const string ResponsesProtocol = "responses";

    /// <summary>The <c>protocol</c> value that selects the Anthropic Messages client; it is matched ignoring case.</summary>
    public const string AnthropicProtocol = "anthropic";

    /// <summary>
    ///     The <c>protocol</c> values a settings file accepts besides a blank one, matched ignoring case. The settings
    ///     validator and its error message read this list, so a new protocol is one value here, one client class and its
    ///     branch in <c>Repl.CreateDefaultClient</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> Protocols = [ChatCompletionsProtocol, ResponsesProtocol, AnthropicProtocol];
}

/// <summary>
///     Provider settings: the endpoint, the apiKey reference and <c>Auth</c> (<c>provider.auth</c>), the sign-in method
///     that replaces the API key. Its only value is <see cref="ChatGptAuth" />.
/// </summary>
public record ProviderSettings([property: JsonPropertyName("endpoint")] string? Endpoint = null, [property: JsonPropertyName("apiKey")] string? ApiKey = null, [property: JsonPropertyName("auth")] string? Auth = null)
{
    /// <summary>The <c>provider.auth</c> value for the ChatGPT sign-in (<c>codeninja login chatgpt</c>).</summary>
    public const string ChatGptAuth = "chatgpt";
}

/// <summary>
///     Model sampling parameters (temperature, top_p, top_k).
/// </summary>
public record SamplingSettings([property: JsonPropertyName("temperature")] double? Temperature = null, [property: JsonPropertyName("topP")] double? TopP = null, [property: JsonPropertyName("topK")] int? TopK = null);
