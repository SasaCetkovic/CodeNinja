using System.Text.Json.Serialization;

namespace CodeNinja.Config;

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
    public const string ChatGptAuth = "chatgpt";
}
