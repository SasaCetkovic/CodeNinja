using CodeNinja.Config;
using CodeNinja.Prompts;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
/// Assembles the byte-stable prefix held outside the transcript (AD-5, AD-13).
/// In v1 (Story 1.5), the prefix is one system message consisting of:
/// 1. The profile's prompt variant
/// 2. AGENTS.md from the project root (if present)
/// 3. CLAUDE.md from the project root (if present)
/// 4. ~/.claude/CLAUDE.md from the user profile (if present)
/// Nested instruction files in subdirectories are explicitly not loaded in v1.
/// </summary>
public static class PromptAssembler
{
    /// <summary>
    /// Builds the request's <c>tools</c> parameter for the stable prefix: the tools sorted by name (ordinal).
    /// Each built-in tool already carries a canonical (key-sorted) schema.
    /// </summary>
    public static IReadOnlyList<AITool> BuildToolsParameter(IEnumerable<AITool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
    }

    public static ChatMessage BuildStablePrefix(
        string projectRoot,
        Profile profile,
        string? userHomeDir = null)
    {
        return BuildStablePrefix(BuildPrefixParts(projectRoot, profile, userHomeDir));
    }

    /// <summary>
    /// Joins the prefix parts into the one system message: variant, then instruction files, separated by a blank line.
    /// </summary>
    public static ChatMessage BuildStablePrefix(PrefixParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var sections = new List<string>(2);
        if (parts.Variant.Length > 0) sections.Add(parts.Variant);
        if (parts.Instructions.Length > 0) sections.Add(parts.Instructions);
        return new ChatMessage(ChatRole.System, string.Join("\n\n", sections));
    }

    /// <summary>
    /// Reads the separate prefix part texts once, so they can be both assembled and hashed (AD-14):
    /// the trimmed prompt variant, and the joined AGENTS.md / CLAUDE.md / ~/.claude/CLAUDE.md text.
    /// </summary>
    public static PrefixParts BuildPrefixParts(
        string projectRoot,
        Profile profile,
        string? userHomeDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(profile);

        string home = userHomeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // 1. Profile prompt variant
        string variantContent = PromptVariants.GetVariant(profile.PromptVariant);
        string variant = string.IsNullOrWhiteSpace(variantContent) ? string.Empty : variantContent.Trim();

        var sections = new List<string>();

        // 2. Project root AGENTS.md
        AddFile(sections, Path.Combine(projectRoot, "AGENTS.md"));

        // 3. Project root CLAUDE.md
        AddFile(sections, Path.Combine(projectRoot, "CLAUDE.md"));

        // 4. User-level ~/.claude/CLAUDE.md
        if (!string.IsNullOrWhiteSpace(home))
        {
            AddFile(sections, Path.Combine(home, ".claude", "CLAUDE.md"));
        }

        return new PrefixParts(variant, string.Join("\n\n", sections));
    }

    private static void AddFile(List<string> sections, string path)
    {
        if (File.Exists(path))
        {
            string content = File.ReadAllText(path);
            if (!string.IsNullOrWhiteSpace(content))
            {
                sections.Add(content.Trim());
            }
        }
    }
}

/// <summary>
/// The stable-prefix part texts built in Epic 1: the prompt variant and the joined instruction files.
/// </summary>
public sealed record PrefixParts(string Variant, string Instructions);
