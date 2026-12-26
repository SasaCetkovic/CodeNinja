using System.Text.Json.Serialization;

namespace CodeNinja.Config;

public record McpSettings(
    [property: JsonPropertyName("servers")] Dictionary<string, McpServerSettings>? Servers = null,
    [property: JsonPropertyName("connectTimeout")] int? ConnectTimeout = null,
    [property: JsonPropertyName("exposure")] string? Exposure = null)
{
    public const int DefaultConnectTimeout = 10;
    public const string DefaultExposure = "direct";
    public const string Discovery = "discovery";
}

public record McpServerSettings(
    [property: JsonPropertyName("command")]
    string? Command = null,
    [property: JsonPropertyName("args")]
    List<string>? Args = null,
    [property: JsonPropertyName("url")]
    string? Url = null,
    [property: JsonPropertyName("env")]
    Dictionary<string, string>? Env = null,
    [property: JsonPropertyName("access")]
    string? Access = null,
    [property: JsonPropertyName("readOnlyHint")]
    bool? ReadOnlyHint = null,
    [property: JsonPropertyName("tools")]
    McpToolAllowDenySettings? Tools = null,
    [property: JsonPropertyName("type")]
    string? Type = null,
    [property: JsonPropertyName("headers")]
    Dictionary<string, string>? Headers = null);

public record McpToolAllowDenySettings([property: JsonPropertyName("allow")] List<string>? Allow = null, [property: JsonPropertyName("deny")] List<string>? Deny = null);
