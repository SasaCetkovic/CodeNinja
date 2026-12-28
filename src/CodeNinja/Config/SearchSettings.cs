using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// Merge sensitive file patterns by union so project settings cannot weaken the user's denylist.
public record SearchSettings([property: JsonPropertyName("respectIgnore")] bool? RespectIgnore = false, [property: JsonPropertyName("sensitiveFiles")] IReadOnlyList<string>? SensitiveFiles = null)
{
    // Slash patterns are root-relative: include both the root directory and nested copies.
    public static readonly IReadOnlyList<string> DefaultSensitiveFiles =
    [
        ".env", "*.pem", "*.key", "*.pfx", "*.p12", "id_*", ".npmrc", ".pypirc", ".netrc", ".git-credentials",
        "secrets.*", "auth.json", "credentials.json", ".mcp.json",
        ".git", ".git/**", "**/.git/**", ".claude/**", "**/.claude/**", ".codeninja/**", "**/.codeninja/**",
        ".ssh/**", "**/.ssh/**", ".aws/**", "**/.aws/**"
    ];
}
