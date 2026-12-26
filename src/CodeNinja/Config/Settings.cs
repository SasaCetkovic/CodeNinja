using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// Profile names are case-insensitive, but provider keys must match exactly.
public record Settings(
    [property: JsonPropertyName("defaultProfile")]
    string? DefaultProfile = null,
    [property: JsonPropertyName("profiles")]
    List<Profile>? Profiles = null,
    [property: JsonPropertyName("providers")]
    Dictionary<string, ProviderDefinition>? Providers = null,
    [property: JsonPropertyName("tools")]
    ToolSettings? Tools = null,
    [property: JsonPropertyName("hooks")]
    HookSettings? Hooks = null,
    [property: JsonPropertyName("jev")]
    JevSettings? Jev = null,
    [property: JsonPropertyName("mcp")]
    McpSettings? Mcp = null,
    [property: JsonPropertyName("codeIntel")]
    CodeIntelSettings? CodeIntel = null,
    [property: JsonPropertyName("search")]
    SearchSettings? Search = null,
    [property: JsonPropertyName("claude")]
    ClaudeSettings? Claude = null,
    [property: JsonPropertyName("context")]
    ContextSettings? Context = null,
    [property: JsonPropertyName("handoff")]
    HandoffSettings? Handoff = null,
    [property: JsonPropertyName("agents")]
    AgentsSettings? Agents = null,
    [property: JsonPropertyName("lsp")]
    LspSettings? Lsp = null,
    [property: JsonPropertyName("logging")]
    LoggingSettings? Logging = null,
    [property: JsonPropertyName("editor")]
    EditorSettings? Editor = null,
    [property: JsonPropertyName("tmux")]
    TmuxSettings? Tmux = null,
    [property: JsonPropertyName("chat")]
    ChatSettings? Chat = null,
    [property: JsonPropertyName("herdr")]
    HerdrSettings? Herdr = null,
    [property: JsonPropertyName("effort")]
    string? Effort = null,
    [property: JsonPropertyName("harness")]
    HarnessSettings? Harness = null)
{
    // Invocation policy, never deserialized or taken from a saved session.
    [JsonIgnore]
    internal bool Restricted { get; init; }
}
