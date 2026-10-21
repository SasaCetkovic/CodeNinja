using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     One provider a profile's <c>provider</c> names: the value of <c>providers.&lt;name&gt;</c>. <c>Endpoint</c> is the
///     base URL (null for the client's own default, which only the <c>anthropic</c> protocol and the ChatGPT sign-in have),
///     <c>ApiKey</c> its key, written as a <c>${VAR}</c> reference, <c>Protocol</c> one of <see cref="Profile.Protocols" />
///     (any case; blank or null is <see cref="Profile.ChatCompletionsProtocol" />), and <c>Auth</c> the sign-in that
///     replaces the key, whose only value is <see cref="ChatGptAuth" />. The shipped definitions are the defaults layer
///     (<see cref="DefaultProviders" />); a higher layer's definition replaces the same-named one whole.
/// </summary>
public record ProviderDefinition(
    [property: JsonPropertyName("endpoint")]
    string? Endpoint = null,
    [property: JsonPropertyName("apiKey")]
    string? ApiKey = null,
    [property: JsonPropertyName("protocol")]
    string? Protocol = null,
    [property: JsonPropertyName("auth")]
    string? Auth = null)
{
    /// <summary>The <c>auth</c> value of the ChatGPT sign-in (<c>codeninja login chatgpt</c>).</summary>
    public const string ChatGptAuth = "chatgpt";
}
