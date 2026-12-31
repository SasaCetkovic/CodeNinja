using System.Text.Json.Serialization;

namespace CodeNinja.Config;

// MaxRepairs must distinguish zero (disable repairs) from null (inherit).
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
    ReadToolSettings? Read = null,
    [property: JsonPropertyName("zsh")]
    ZshToolSettings? Zsh = null,
    [property: JsonPropertyName("verify")]
    VerifyToolSettings? Verify = null)
{
    public const int DefaultMaxResultChars = 10000;

    // The invocation client requires a positive integer even when no limit is set.
    public const int DefaultMaxIterations = int.MaxValue;

    public const int DefaultTimeoutSeconds = 120;

    public const int DefaultMaxRepairs = 2;

    [JsonIgnore]
    public int EffectiveMaxResultChars => MaxResultChars ?? DefaultMaxResultChars;

    [JsonIgnore]
    public int EffectiveMaxIterations => MaxIterations is > 0 and var value ? value : DefaultMaxIterations;

    [JsonIgnore]
    public int EffectiveTimeoutSeconds => TimeoutSeconds is > 0 and var value ? value : DefaultTimeoutSeconds;
}

public record ReadToolSettings([property: JsonPropertyName("maxFullChars")] int? MaxFullChars = null)
{
    public const int DefaultMaxFullChars = 100_000;

    [JsonIgnore]
    public int EffectiveMaxFullChars => MaxFullChars is > 0 and var value ? value : DefaultMaxFullChars;
}

public interface IShellToolSettings
{
    // Settings cap the timeout in seconds, but tool calls specify milliseconds.
    int? Timeout { get; }

    IReadOnlyList<string>? ReadOnlyPrefixes { get; }
}

public record BashToolSettings([property: JsonPropertyName("timeout")] int? Timeout = null, [property: JsonPropertyName("readOnlyPrefixes")] IReadOnlyList<string>? ReadOnlyPrefixes = null) : IShellToolSettings
{
    // Match Claude Code's ten-minute cap and two-minute default.
    public const int DefaultTimeoutSeconds = 600;

    public const int DefaultCallTimeoutMs = 120_000;

    public static readonly IReadOnlyList<string> DefaultReadOnlyPrefixes =
    [
        "git log", "git diff", "git show", "git status", "git blame",
        "ls", "cat", "head", "tail", "wc", "pwd", "grep", "rg"
    ];
}

public record ZshToolSettings([property: JsonPropertyName("timeout")] int? Timeout = null, [property: JsonPropertyName("readOnlyPrefixes")] IReadOnlyList<string>? ReadOnlyPrefixes = null) : IShellToolSettings
{
    public const int DefaultTimeoutSeconds = BashToolSettings.DefaultTimeoutSeconds;
    public const int DefaultCallTimeoutMs = BashToolSettings.DefaultCallTimeoutMs;
    public static readonly IReadOnlyList<string> DefaultReadOnlyPrefixes = BashToolSettings.DefaultReadOnlyPrefixes;
}

public record PowerShellToolSettings([property: JsonPropertyName("timeout")] int? Timeout = null, [property: JsonPropertyName("readOnlyPrefixes")] IReadOnlyList<string>? ReadOnlyPrefixes = null) : IShellToolSettings
{
    public const int DefaultTimeoutSeconds = 600;

    public const int DefaultCallTimeoutMs = 120_000;

    public static readonly IReadOnlyList<string> DefaultReadOnlyPrefixes =
    [
        "git log", "git diff", "git show", "git status", "git blame",
        "Get-ChildItem", "Get-Content", "Get-Item", "Get-Location", "Select-String", "Test-Path", "Resolve-Path",
        "ls", "dir", "cat", "pwd", "rg"
    ];
}
