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
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(profile);

        string home = userHomeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var sections = new List<string>();

        // 1. Profile prompt variant
        string variantContent = PromptVariants.GetVariant(profile.PromptVariant);
        if (!string.IsNullOrWhiteSpace(variantContent))
        {
            sections.Add(variantContent.Trim());
        }

        // 2. Project root AGENTS.md
        string projectAgentsPath = Path.Combine(projectRoot, "AGENTS.md");
        if (File.Exists(projectAgentsPath))
        {
            string content = File.ReadAllText(projectAgentsPath);
            if (!string.IsNullOrWhiteSpace(content))
            {
                sections.Add(content.Trim());
            }
        }

        // 3. Project root CLAUDE.md
        string projectClaudePath = Path.Combine(projectRoot, "CLAUDE.md");
        if (File.Exists(projectClaudePath))
        {
            string content = File.ReadAllText(projectClaudePath);
            if (!string.IsNullOrWhiteSpace(content))
            {
                sections.Add(content.Trim());
            }
        }

        // 4. User-level ~/.claude/CLAUDE.md
        if (!string.IsNullOrWhiteSpace(home))
        {
            string userClaudePath = Path.Combine(home, ".claude", "CLAUDE.md");
            if (File.Exists(userClaudePath))
            {
                string content = File.ReadAllText(userClaudePath);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    sections.Add(content.Trim());
                }
            }
        }

        string fullContent = string.Join("\n\n", sections);
        return new ChatMessage(ChatRole.System, fullContent);
    }
}
