using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>
///     Tool execution settings. <c>Shell</c> (<c>tools.shell</c>, a <see cref="Shells" /> value) picks the session's one shell
///     tool; null is the platform default. <c>MaxRepairs</c> (<c>tools.maxRepairs</c>, a non-negative integer) bounds the
///     re-requests of a malformed tool-call attempt, and its <c>0</c> is a set value. A null number is unset: a lower layer,
///     and in the end the <c>Default*</c> constant, applies.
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
    PowerShellToolSettings? PowerShell = null,
    [property: JsonPropertyName("maxRepairs")]
    int? MaxRepairs = null,
    [property: JsonPropertyName("read")]
    ReadToolSettings? Read = null)
{
    /// <summary><c>tools.maxResultChars</c> when unset.</summary>
    public const int DefaultMaxResultChars = 10000;

    /// <summary>Effectively unlimited: the invocation client requires a positive integer even when no limit is set.</summary>
    public const int DefaultMaxIterations = int.MaxValue;

    /// <summary><c>tools.timeoutSeconds</c> when unset.</summary>
    public const int DefaultTimeoutSeconds = 120;

    /// <summary>Re-requests of a malformed tool-call attempt when <c>tools.maxRepairs</c> is unset.</summary>
    public const int DefaultMaxRepairs = 2;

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

/// <summary>
///     Settings of the <c>Read</c> tool (<c>tools.read.*</c>).
/// </summary>
public record ReadToolSettings([property: JsonPropertyName("maxFullChars")] int? MaxFullChars = null)
{
    /// <summary>
    ///     Longest result, in characters (UTF-16 units), of a <c>Read</c> call with <c>full: true</c> when
    ///     <c>tools.read.maxFullChars</c> is unset.
    /// </summary>
    public const int DefaultMaxFullChars = 100_000;

    /// <summary>The effective bound: a positive <see cref="MaxFullChars" />, else <see cref="DefaultMaxFullChars" />.</summary>
    [JsonIgnore]
    public int EffectiveMaxFullChars => MaxFullChars is > 0 and var value ? value : DefaultMaxFullChars;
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
public record BashToolSettings([property: JsonPropertyName("timeout")] int? Timeout = null, [property: JsonPropertyName("readOnlyPrefixes")] IReadOnlyList<string>? ReadOnlyPrefixes = null) : IShellToolSettings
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
public record PowerShellToolSettings([property: JsonPropertyName("timeout")] int? Timeout = null, [property: JsonPropertyName("readOnlyPrefixes")] IReadOnlyList<string>? ReadOnlyPrefixes = null) : IShellToolSettings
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
