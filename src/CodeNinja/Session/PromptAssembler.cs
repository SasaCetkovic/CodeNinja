using CodeNinja.Config;
using CodeNinja.CodeIntel;
using CodeNinja.Prompts;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
/// Assembles the byte-stable prefix held outside the transcript (AD-5, AD-13).
/// The prefix is one system message consisting of:
/// 1. The profile's prompt variant
/// 2. The optional child/type prompt
/// 3. AGENTS.md from the project root (if present)
/// 4. CLAUDE.md from the project root (if present)
/// 5. ~/.claude/CLAUDE.md from the user profile (if present)
/// 6. The frozen skill metadata catalog (if supplied and nonempty)
/// 7. The frozen, budgeted repository map (if supplied and nonempty)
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
        string? userHomeDir = null,
        RepoMapSnapshot? repoMap = null,
        string catalogText = "",
        string typePrompt = "")
    {
        return BuildStablePrefix(BuildPrefixParts(projectRoot, profile, userHomeDir, repoMap, catalogText, typePrompt));
    }

    /// <summary>
    /// Joins the prefix parts into one system message: variant, optional child/type prompt, instructions, catalog, then map.
    /// </summary>
    public static ChatMessage BuildStablePrefix(PrefixParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var sections = new List<string>(5);
        if (parts.Variant.Length > 0) sections.Add(parts.Variant);
        if (parts.TypePrompt.Length > 0) sections.Add(parts.TypePrompt);
        if (parts.Instructions.Length > 0) sections.Add(parts.Instructions);
        if (parts.Catalog.Length > 0) sections.Add(parts.Catalog);
        if (parts.RepoMap.Length > 0) sections.Add(parts.RepoMap);
        return new ChatMessage(ChatRole.System, string.Join("\n\n", sections));
    }

    /// <summary>
    /// Reads the separate prefix part texts once, so they can be both assembled and hashed (AD-14):
    /// the trimmed prompt variant, joined instruction files, and supplied frozen catalog and map.
    /// </summary>
    public static PrefixParts BuildPrefixParts(
        string projectRoot,
        Profile profile,
        string? userHomeDir = null,
        RepoMapSnapshot? repoMap = null,
        string catalogText = "",
        string typePrompt = "")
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

        return new PrefixParts(variant, string.Join("\n\n", sections), repoMap?.Text ?? string.Empty, catalogText, typePrompt);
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
/// Stable-prefix part texts, with optional frozen repository map and skill catalog.
/// </summary>
public sealed record PrefixParts(string Variant, string Instructions, string RepoMap = "", string Catalog = "", string TypePrompt = "");
