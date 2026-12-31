using System.Collections.Frozen;
using System.Text.Json.Serialization;

namespace CodeNinja.Config;

/// <summary>Model-facing exposure, independent of provider, permission mode and external CLI profiles.</summary>
public sealed record HarnessSettings(
    [property: JsonPropertyName("preset")] string? Preset = null,
    [property: JsonPropertyName("repoMapTokens")] int? RepoMapTokens = null,
    [property: JsonPropertyName("tools")] IReadOnlyList<string>? Tools = null)
{
    // Deliberately closed: no repair handlers, wildcard aliases or MCP dispatchers.
    internal static IReadOnlySet<string> KnownTools { get; } = new[]
    {
        "Bash", "Zsh", "PowerShell", "Read", "Grep", "Glob", "Search", "Symbols", "LSP", "Write", "Edit", "Delete",
        "Agent", "Skill", "ChatPost", "ChatRead", "RequestInput", VerifyToolSettings.ToolName
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static bool IsPreset(string value) => value is "standard" or "lean" or "minimal" or "custom";

    // A changed preset starts with its own defaults. A partial override of the same preset
    // inherits individual keys, with an explicit array replacing (never adding to) the old one.
    internal bool ChangesPreset(string? previous) => Preset is not null && Preset != (previous ?? "standard");

    internal static HarnessSettings Merge(HarnessSettings lower, HarnessSettings higher) =>
        higher.ChangesPreset(lower.Preset)
            ? higher
            : new(higher.Preset ?? lower.Preset, higher.RepoMapTokens ?? lower.RepoMapTokens, higher.Tools ?? lower.Tools);

    internal void ValidateEffective(string path, ToolSettings? settings)
    {
        Validate(path, merged: true);
        var shell = Shells.ToolName(settings);
        if (Tools?.Any(name => Shells.IsTool(name) && name != shell) == true)
        {
            throw new SettingsValidationException(path, "harness.tools", $"Use only the selected shell ({shell}); change tools.shell or omit the other shell");
        }
        if (Tools is { } tools && tools.Contains(VerifyToolSettings.ToolName, StringComparer.Ordinal) && !tools.Contains(shell, StringComparer.Ordinal))
        {
            throw new SettingsValidationException(path, "harness.tools", $"Verify requires the selected shell ({shell}); include it or omit Verify");
        }
    }

    internal void Validate(string path, bool merged = false)
    {
        if (Preset is not null && !IsPreset(Preset))
        {
            throw new SettingsValidationException(path, "harness.preset", "Expected standard, lean, minimal or custom");
        }

        if (RepoMapTokens is < 0 || Preset == "minimal" && RepoMapTokens is > 0)
        {
            throw new SettingsValidationException(path, "harness.repoMapTokens", "Use a non-negative integer; minimal requires zero");
        }

        if (Tools is null)
        {
            if (merged && Preset == "custom")
            {
                throw new SettingsValidationException(path, "harness.tools", "custom requires an explicit list of tools");
            }
            return;
        }

        if (Tools.Count == 0 || Preset != "custom" && (merged || Preset is not null))
        {
            throw new SettingsValidationException(path, "harness.tools", "Only custom accepts a non-empty tool list");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in Tools)
        {
            if (!KnownTools.Contains(name) || !seen.Add(name))
            {
                throw new SettingsValidationException(path, "harness.tools", $"Unknown or duplicate tool '{name}'; use exact built-in names");
            }
        }

        if (seen.Contains("RequestInput") && !seen.Contains("Agent"))
        {
            throw new SettingsValidationException(path, "harness.tools", "Only a child may call RequestInput; include Agent or remove RequestInput");
        }

        if (Tools.Count == 1 && Shells.IsTool(Tools[0]))
        {
            throw new SettingsValidationException(path, "harness.tools", "For shell-only exposure use minimal in an isolated trusted session");
        }
    }
}
