using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Root settings record tree for CodeNinja.
///     Serves as the single source of truth for all components. <c>Profiles</c> is the merged <c>profiles</c> array in
///     layer order (<see cref="SettingsLoader.MergeSettings" />); names are unique ignoring case. <c>Providers</c> is the
///     merged <c>providers</c> map over the shipped definitions (<see cref="DefaultProviders" />), names matched exactly.
/// </summary>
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
    string? Effort = null);
