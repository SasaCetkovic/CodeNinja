using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Root settings record tree for CodeNinja.
///     Serves as the single source of truth for all components (AD-13).
/// </summary>
public record Settings(
    [property: JsonPropertyName("defaultProfile")]
    string? DefaultProfile = null,
    [property: JsonPropertyName("profiles")]
    Dictionary<string, Profile>? Profiles = null,
    [property: JsonPropertyName("providers")]
    ProvidersSettings? Providers = null,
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
    LspSettings? Lsp = null
);

/// <summary>
///     Model profile definition (AD-4, AD-13). <c>ContextWindow</c> (<c>contextWindow</c>) is the model's context window in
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
///     model to change approach (FR29). Null means calls are never stopped.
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
    int? LoopLimit = null
)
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
public record ProviderSettings(
    [property: JsonPropertyName("endpoint")]
    string? Endpoint = null,
    [property: JsonPropertyName("apiKey")]
    string? ApiKey = null,
    [property: JsonPropertyName("auth")]
    string? Auth = null
)
{
    /// <summary>The <c>provider.auth</c> value for the ChatGPT sign-in (<c>codeninja login chatgpt</c>).</summary>
    public const string ChatGptAuth = "chatgpt";
}

/// <summary>
///     Settings of the providers component (<c>providers.*</c>, AD-4).
/// </summary>
public record ProvidersSettings(
    [property: JsonPropertyName("maxRepairs")]
    int? MaxRepairs = null
)
{
    /// <summary>
    ///     Re-requests of a malformed tool-call attempt when <c>providers.maxRepairs</c> is unset.
    /// </summary>
    public const int DefaultMaxRepairs = 2;
}

/// <summary>
///     Settings of the context display and automatic handoff (<c>context.*</c>, FR26, FR28). <c>WarnPercent</c>
///     (<c>context.warnPercent</c>) is the fill, in percent of the current profile's <c>contextWindow</c>, at which the REPL
///     prints one warning line: an integer from 1 to 100, <see cref="DefaultWarnPercent" /> when unset. The warning re-arms
///     once the fill drops below it. <c>HandoffPercent</c> (<c>context.handoffPercent</c>, 1 to 100,
///     <see cref="DefaultHandoffPercent" /> when unset) is the fill above which a one-shot run hands off to a fresh session
///     after a model round; the fill must also have grown past the session's starting fill (the first provider-reported
///     prompt tokens of the startup session or of the fresh session after a handoff), so a session that already starts
///     over the threshold hands off only once it grows. <c>MaxHandoffs</c> (<c>context.maxHandoffs</c>, 0 to 100,
///     <see cref="DefaultMaxHandoffs" /> when unset) is how many times one run may hand off. Once the run has used them up,
///     the threshold no longer hands off and the run continues in its current session (<c>0</c> turns the threshold handoff
///     off), while a too-long rejection at the limit ends the run with code 1. They are global settings that apply to every
///     profile; layers merge key by key.
/// </summary>
public record ContextSettings(
    [property: JsonPropertyName("warnPercent")]
    int? WarnPercent = null,
    [property: JsonPropertyName("handoffPercent")]
    int? HandoffPercent = null,
    [property: JsonPropertyName("maxHandoffs")]
    int? MaxHandoffs = null
)
{
    /// <summary>
    ///     The fill, in percent, that prints the context warning when <c>context.warnPercent</c> is unset.
    /// </summary>
    public const int DefaultWarnPercent = 60;

    /// <summary>
    ///     The fill, in percent, above which a one-shot run hands off when <c>context.handoffPercent</c> is unset.
    /// </summary>
    public const int DefaultHandoffPercent = 80;

    /// <summary>
    ///     The automatic handoffs one one-shot run may make when <c>context.maxHandoffs</c> is unset; at the limit the
    ///     threshold no longer hands off, and a too-long rejection ends the run.
    /// </summary>
    public const int DefaultMaxHandoffs = 3;
}

/// <summary>
///     Settings of <c>/handoff</c> (<c>handoff.*</c>, FR27). <c>TestCommands</c> (<c>handoff.testCommands</c>) are the
///     commands whose latest <c>Bash</c> or <c>PowerShell</c> run the handoff file shows as its test output: an array of
///     non-empty strings, <see cref="DefaultTestCommands" /> when unset. A command matches an entry that appears in it with a
///     word boundary on both sides. A higher layer's list replaces the lower one.
/// </summary>
public record HandoffSettings(
    [property: JsonPropertyName("testCommands")]
    IReadOnlyList<string>? TestCommands = null
)
{
    /// <summary>
    ///     The test commands a handoff looks for when <c>handoff.testCommands</c> is unset.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultTestCommands =
        ["dotnet test", "npm test", "pytest", "go test", "cargo test"];
}

/// <summary>
///     Settings of sub-agents (<c>agents.*</c>, AD-9). <c>Runners</c> (<c>agents.runners</c>) forces agent types onto a
///     runtime: a key is an agent type name, matched exactly and case-sensitively, or <see cref="AllTypes" />, and a value is
///     one of <see cref="RunnerValues" />, matched exactly. A type runs on its own name's entry, else the
///     <see cref="AllTypes" /> entry, else its own <c>runner</c>, else as a CodeNinja child; a call without
///     <c>subagent_type</c> runs on the <see cref="AllTypes" /> entry, else as a CodeNinja child. Layers merge entry by
///     entry, a higher layer's entry for the same name winning.
/// </summary>
public record AgentsSettings(
    [property: JsonPropertyName("runners")]
    Dictionary<string, string>? Runners = null
)
{
    /// <summary>The <c>agents.runners</c> key that applies to every agent type and to calls without a type.</summary>
    public const string AllTypes = "*";

    /// <summary>The <c>agents.runners</c> value that runs a CodeNinja child instead of an external CLI.</summary>
    public const string CodeNinjaRunner = "codeninja";

    /// <summary>
    ///     The values <c>agents.runners</c> accepts: the external runners <c>claude</c> and <c>agy</c> (spelled out here,
    ///     since Config may not reference Agents) and <see cref="CodeNinjaRunner" />.
    /// </summary>
    public static readonly IReadOnlyList<string> RunnerValues = ["claude", "agy", CodeNinjaRunner];
}

/// <summary>
///     Model sampling parameters (temperature, top_p, top_k).
/// </summary>
public record SamplingSettings(
    [property: JsonPropertyName("temperature")]
    double? Temperature = null,
    [property: JsonPropertyName("topP")]
    double? TopP = null,
    [property: JsonPropertyName("topK")]
    int? TopK = null
);

/// <summary>
///     Tool execution settings. <c>Shell</c> (<c>tools.shell</c>, a <see cref="Shells" /> value) picks the session's one shell
///     tool; null is the platform default. A null number is unset: a lower layer, and in the end the <c>Default*</c>
///     constant, applies.
/// </summary>
public record ToolSettings(
    [property: JsonPropertyName("maxResultChars")]
    int? MaxResultChars = null,
    [property: JsonPropertyName("maxIterations")]
    int? MaxIterations = null,
    [property: JsonPropertyName("timeoutSeconds")]
    int? TimeoutSeconds = null,
    [property: JsonPropertyName("bash")]
    BashToolSettings? Bash = null,
    [property: JsonPropertyName("shell")]
    string? Shell = null,
    [property: JsonPropertyName("powershell")]
    PowerShellToolSettings? PowerShell = null
)
{
    /// <summary><c>tools.maxResultChars</c> when unset.</summary>
    public const int DefaultMaxResultChars = 10000;

    /// <summary><c>tools.maxIterations</c> when unset.</summary>
    public const int DefaultMaxIterations = 40;

    /// <summary><c>tools.timeoutSeconds</c> when unset.</summary>
    public const int DefaultTimeoutSeconds = 120;

    /// <summary>The effective result cap: <see cref="MaxResultChars" />, else <see cref="DefaultMaxResultChars" />.</summary>
    [JsonIgnore]
    public int EffectiveMaxResultChars => MaxResultChars ?? DefaultMaxResultChars;

    /// <summary>The effective iteration limit: a positive <see cref="MaxIterations" />, else <see cref="DefaultMaxIterations" />.</summary>
    [JsonIgnore]
    public int EffectiveMaxIterations => MaxIterations is > 0 and var value ? value : DefaultMaxIterations;

    /// <summary>The effective per-call timeout: a positive <see cref="TimeoutSeconds" />, else <see cref="DefaultTimeoutSeconds" />.</summary>
    [JsonIgnore]
    public int EffectiveTimeoutSeconds => TimeoutSeconds is > 0 and var value ? value : DefaultTimeoutSeconds;
}

/// <summary>The keys the shell tools' settings (<c>tools.bash</c>, <c>tools.powershell</c>) share.</summary>
public interface IShellToolSettings
{
    /// <summary>The per-call timeout cap in seconds.</summary>
    int? Timeout { get; }

    /// <summary>The command prefixes the shell may run in ask and plan modes.</summary>
    IReadOnlyList<string>? ReadOnlyPrefixes { get; }
}

/// <summary>
///     Settings of the <c>Bash</c> tool (<c>tools.bash.*</c>).
/// </summary>
public record BashToolSettings(
    [property: JsonPropertyName("timeout")]
    int? Timeout = null,
    [property: JsonPropertyName("readOnlyPrefixes")]
    IReadOnlyList<string>? ReadOnlyPrefixes = null
) : IShellToolSettings
{
    /// <summary>
    ///     Per-call timeout cap in seconds when <c>tools.bash.timeout</c> is unset (Claude Code's 10 min max).
    /// </summary>
    public const int DefaultTimeoutSeconds = 600;

    /// <summary>
    ///     Timeout in milliseconds used when a call omits <c>timeout</c> (Claude Code's 2 min default), before the cap.
    /// </summary>
    public const int DefaultCallTimeoutMs = 120_000;

    /// <summary>
    ///     Command prefixes <c>Bash</c> may run in ask and plan modes when <c>tools.bash.readOnlyPrefixes</c> is unset.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultReadOnlyPrefixes =
    [
        "git log", "git diff", "git show", "git status", "git blame",
        "ls", "cat", "head", "tail", "wc", "pwd", "grep", "rg"
    ];
}

/// <summary>
///     Settings of the <c>PowerShell</c> tool (<c>tools.powershell.*</c>).
/// </summary>
public record PowerShellToolSettings(
    [property: JsonPropertyName("timeout")]
    int? Timeout = null,
    [property: JsonPropertyName("readOnlyPrefixes")]
    IReadOnlyList<string>? ReadOnlyPrefixes = null
) : IShellToolSettings
{
    /// <summary>
    ///     Per-call timeout cap in seconds when <c>tools.powershell.timeout</c> is unset.
    /// </summary>
    public const int DefaultTimeoutSeconds = 600;

    /// <summary>
    ///     Timeout in milliseconds used when a call omits <c>timeout</c>, before the cap.
    /// </summary>
    public const int DefaultCallTimeoutMs = 120_000;

    /// <summary>
    ///     Command prefixes <c>PowerShell</c> may run in ask and plan modes when <c>tools.powershell.readOnlyPrefixes</c> is
    ///     unset.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultReadOnlyPrefixes =
    [
        "git log", "git diff", "git show", "git status", "git blame",
        "Get-ChildItem", "Get-Content", "Get-Item", "Get-Location", "Select-String", "Test-Path", "Resolve-Path",
        "ls", "dir", "cat", "pwd", "rg"
    ];
}

/// <summary>
///     Search configuration (AD-11). <c>SensitiveFiles</c> (<c>search.sensitiveFiles</c>) adds patterns to the built-in
///     sensitive-file denylist (<see cref="Config.SensitiveFiles" />); layers merge by union, so patterns only accumulate.
/// </summary>
public record SearchSettings(
    [property: JsonPropertyName("respectIgnore")]
    bool? RespectIgnore = false,
    [property: JsonPropertyName("sensitiveFiles")]
    IReadOnlyList<string>? SensitiveFiles = null
);

/// <summary>
///     Claude compatibility flags (AD-13).
/// </summary>
public record ClaudeSettings(
    [property: JsonPropertyName("hooks")]
    bool? Hooks = true,
    [property: JsonPropertyName("skills")]
    bool? Skills = true,
    [property: JsonPropertyName("agents")]
    bool? Agents = true
);

/// <summary>
///     Hook settings following Claude Code shape (AD-8).
/// </summary>
public record HookSettings(
    [property: JsonPropertyName("askDefault")]
    string? AskDefault = "allow",
    [property: JsonPropertyName("maxStopContinuations")]
    int? MaxStopContinuations = 3,
    [property: JsonPropertyName("sessionStart")]
    List<HookMatcherEntry>? SessionStart = null,
    [property: JsonPropertyName("userPromptSubmit")]
    List<HookMatcherEntry>? UserPromptSubmit = null,
    [property: JsonPropertyName("preToolUse")]
    List<HookMatcherEntry>? PreToolUse = null,
    [property: JsonPropertyName("postToolUse")]
    List<HookMatcherEntry>? PostToolUse = null,
    [property: JsonPropertyName("stop")]
    List<HookMatcherEntry>? Stop = null,
    [property: JsonPropertyName("subagentStop")]
    List<HookMatcherEntry>? SubagentStop = null
);

/// <summary>
///     Hook matcher entry.
/// </summary>
public record HookMatcherEntry(
    [property: JsonPropertyName("matcher")]
    string? Matcher = null,
    [property: JsonPropertyName("hooks")]
    List<HookCommandEntry>? Hooks = null
);

/// <summary>
///     Hook command execution entry.
/// </summary>
public record HookCommandEntry(
    [property: JsonPropertyName("type")]
    string? Type = "command",
    [property: JsonPropertyName("command")]
    string? Command = null,
    [property: JsonPropertyName("timeout")]
    int? Timeout = null
);

/// <summary>
///     Jev settings (AD-10). Per-point settings live at <c>jev.&lt;point&gt;</c>: <c>threshold</c> (e.g.
///     <c>jev.subagent.route.threshold</c>) and <c>enabled</c> (e.g. <c>jev.skill.hint.enabled: false</c> turns that point off).
///     <c>ApiKey</c> is a <c>${ENV}</c> reference expanded at use; it is never logged.
///     <c>Enabled</c> (<c>jev.enabled</c>) is the user's opt-in and is off by default: Jev sends nothing unless the merged
///     value is exactly <c>true</c>, and unset or null means off. Only user settings can turn it on; the settings loader
///     ignores, with a warning, a project layer that sets <c>jev.enabled: true</c>, <c>jev.&lt;point&gt;.enabled: true</c>
///     or a non-empty <c>jev.apiKey</c>.
/// </summary>
public record JevSettings(
    [property: JsonPropertyName("timeout")]
    int? Timeout = 2,
    [property: JsonPropertyName("preview")]
    bool? Preview = false,
    [property: JsonPropertyName("model")]
    string? Model = "jev-latest",
    [property: JsonPropertyName("apiKey")]
    string? ApiKey = "${TYPESAFE_API_KEY}",
    [property: JsonPropertyName("search")]
    JevSearchSettings? Search = null,
    [property: JsonPropertyName("subagent")]
    JevSubagentSettings? Subagent = null,
    [property: JsonPropertyName("skill")]
    JevSkillSettings? Skill = null,
    [property: JsonPropertyName("hook")]
    JevHookSettings? Hook = null,
    [property: JsonPropertyName("enabled")]
    bool? Enabled = null
);

/// <summary>
///     <c>jev.search.*</c> decision points.
/// </summary>
public record JevSearchSettings(
    [property: JsonPropertyName("rerank")]
    JevDecisionPointSettings? Rerank = null
);

/// <summary>
///     <c>jev.subagent.*</c> decision points.
/// </summary>
public record JevSubagentSettings(
    [property: JsonPropertyName("route")]
    JevDecisionPointSettings? Route = null
);

/// <summary>
///     <c>jev.skill.*</c> decision points.
/// </summary>
public record JevSkillSettings(
    [property: JsonPropertyName("hint")]
    JevDecisionPointSettings? Hint = null
);

/// <summary>
///     <c>jev.hook.*</c> decision points.
/// </summary>
public record JevHookSettings(
    [property: JsonPropertyName("askBrake")]
    JevDecisionPointSettings? AskBrake = null
);

/// <summary>
///     Settings for an individual Jev decision point. <c>Threshold</c> is the minimum confidence in [0, 1];
///     <c>Enabled: false</c> turns the point off so it returns its fallback without a request. Unset means enabled once Jev
///     itself is enabled (<c>jev.enabled</c>); a project layer can set it to <c>false</c> but not to <c>true</c>.
/// </summary>
public record JevDecisionPointSettings(
    [property: JsonPropertyName("threshold")]
    double? Threshold = null,
    [property: JsonPropertyName("enabled")]
    bool? Enabled = null
);

/// <summary>
///     MCP server configuration (AD-13).
/// </summary>
public record McpSettings(
    [property: JsonPropertyName("servers")]
    Dictionary<string, McpServerSettings>? Servers = null,
    [property: JsonPropertyName("connectTimeout")]
    int? ConnectTimeout = null
)
{
    public const int DefaultConnectTimeout = 10;
}

/// <summary>
///     Single MCP server configuration.
/// </summary>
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
    Dictionary<string, string>? Headers = null
);

/// <summary>
///     Allow/deny rules for MCP server tools.
/// </summary>
public record McpToolAllowDenySettings(
    [property: JsonPropertyName("allow")]
    List<string>? Allow = null,
    [property: JsonPropertyName("deny")]
    List<string>? Deny = null
);

/// <summary>
///     Language server settings for the <c>LSP</c> tool (AD-18). <c>Timeout</c> (<c>lsp.timeout</c>) bounds one call, in
///     seconds: server start, the readiness wait and the request. <c>Servers</c> (<c>lsp.servers</c>) overrides the command
///     of a built-in server, keyed by one of <see cref="ServerIds" />, matched ignoring case; a higher layer's entry
///     replaces the lower entry for the same id, as <c>mcp.servers</c> entries do.
/// </summary>
public record LspSettings(
    [property: JsonPropertyName("servers")]
    Dictionary<string, LspServerSettings>? Servers = null,
    [property: JsonPropertyName("timeout")]
    int? Timeout = null
)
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
public record LspServerSettings(
    [property: JsonPropertyName("command")]
    string? Command = null,
    [property: JsonPropertyName("args")]
    List<string>? Args = null
);

/// <summary>
///     Tree-sitter code intelligence configuration (AD-12). <c>codeIntel.repoMapTokens</c> is the repository map budget in
///     tokens by <see cref="TokenEstimator" /> (one per four UTF-8 bytes, rounded up; not the model's tokenizer), default
///     4096: the map, heading included, never exceeds it. <c>0</c> or less turns the map off. It is one global setting
///     that applies to every profile; profiles have no budget of their own.
/// </summary>
public record CodeIntelSettings(
    [property: JsonPropertyName("repoMapTokens")]
    int? RepoMapTokens = 4096
);
