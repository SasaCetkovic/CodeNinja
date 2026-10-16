using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Language server settings for the <c>LSP</c> tool. <c>Timeout</c> (<c>lsp.timeout</c>) bounds one call, in
///     seconds: server start, the readiness wait and the request. <c>Servers</c> (<c>lsp.servers</c>) overrides the command
///     of a built-in server, keyed by one of <see cref="ServerIds" />, matched ignoring case; a higher layer's entry
///     replaces the lower entry for the same id, as <c>mcp.servers</c> entries do.
/// </summary>
public record LspSettings([property: JsonPropertyName("servers")] Dictionary<string, LspServerSettings>? Servers = null, [property: JsonPropertyName("timeout")] int? Timeout = null)
{
    public const int DefaultTimeout = 60;

    /// <summary>
    ///     The ids <c>lsp.servers</c> accepts, one per built-in server (spelled out here, since Config may not reference
    ///     Lsp, whose server table must use the same ids).
    /// </summary>
    public static readonly IReadOnlyList<string> ServerIds = ["csharp", "go", "python", "rust", "typescript"];
}

/// <summary>
///     One <c>lsp.servers.&lt;id&gt;</c> entry: the command that starts the server (required) and its arguments.
/// </summary>
public record LspServerSettings([property: JsonPropertyName("command")] string? Command = null, [property: JsonPropertyName("args")] List<string>? Args = null);
