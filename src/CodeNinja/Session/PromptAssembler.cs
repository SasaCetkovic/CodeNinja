using CodeNinja.CodeIntel;
using CodeNinja.Config;
using CodeNinja.Prompts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
///     Assembles the byte-stable prefix held outside the transcript (AD-5, AD-13).
///     The prefix is one system message consisting of:
///     1. The profile's prompt variant (project, user or shipped text; see <see cref="PromptLibrary" />)
///     2. The project-root line: the canonical absolute project root, and the absolute <c>file_path</c> rule (DW-112)
///     3. The optional child/type prompt
///     4. AGENTS.md from the project root, or CLAUDE.md from the project root when there is no AGENTS.md (if present)
///     5. ~/.claude/CLAUDE.md from the user profile (if present)
///     6. The frozen skill metadata catalog (if supplied and nonempty)
///     7. The frozen, budgeted repository map (if supplied and nonempty)
///     Nested instruction files in subdirectories are explicitly not loaded in v1.
/// </summary>
public static class PromptAssembler
{
    /// <summary>
    ///     Builds the request's <c>tools</c> parameter for the stable prefix: the tools sorted by name (ordinal).
    ///     Each built-in tool already carries a canonical (key-sorted) schema.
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
        string typePrompt = "",
        PromptLibrary? prompts = null)
    {
        return BuildStablePrefix(BuildPrefixParts(projectRoot, profile, userHomeDir, repoMap, catalogText, typePrompt, prompts));
    }

    /// <summary>
    ///     Joins the prefix parts into one system message: variant, project-root line, optional child/type prompt,
    ///     instructions, catalog, then map. Parts are separated by a blank line; empty parts are skipped.
    /// </summary>
    public static ChatMessage BuildStablePrefix(PrefixParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var sections = new List<string>(6);
        if (parts.Variant.Length > 0) sections.Add(parts.Variant);
        if (parts.ProjectRoot.Length > 0) sections.Add(parts.ProjectRoot);
        if (parts.TypePrompt.Length > 0) sections.Add(parts.TypePrompt);
        if (parts.Instructions.Length > 0) sections.Add(parts.Instructions);
        if (parts.Catalog.Length > 0) sections.Add(parts.Catalog);
        if (parts.RepoMap.Length > 0) sections.Add(parts.RepoMap);

        return new ChatMessage(ChatRole.System, string.Join("\n\n", sections));
    }

    /// <summary>
    ///     Reads the separate prefix part texts once, so they can be both assembled and hashed (AD-14):
    ///     the trimmed prompt variant, the project-root line, joined instruction files, and supplied frozen catalog and map.
    ///     The variant resolves through <paramref name="prompts" />, read fresh on every call; without one, only the shipped
    ///     text is used and no prompt folder is read. It names the session's shell tool, <paramref name="shellTool" />
    ///     (see <see cref="ResolveVariant" />).
    /// </summary>
    /// <exception cref="UnknownPromptException">The profile's variant resolves in no tier.</exception>
    /// <exception cref="PromptException">The variant's prompt file exists but cannot be read.</exception>
    public static PrefixParts BuildPrefixParts(
        string projectRoot,
        Profile profile,
        string? userHomeDir = null,
        RepoMapSnapshot? repoMap = null,
        string catalogText = "",
        string typePrompt = "",
        PromptLibrary? prompts = null,
        string shellTool = BashTool.Name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentNullException.ThrowIfNull(profile);

        var home = userHomeDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // 1. Profile prompt variant
        var variant = ResolveVariant(profile, prompts, shellTool);

        var sections = new List<string>();

        // 2. Project root AGENTS.md, or CLAUDE.md only when there is no AGENTS.md: the two names commonly carry the
        //    same instructions (a copy, a hard link or an `@AGENTS.md` import), which would otherwise load twice
        var agents = Path.Combine(projectRoot, "AGENTS.md");
        AddFile(sections, File.Exists(agents) ? agents : Path.Combine(projectRoot, "CLAUDE.md"));

        // 4. User-level ~/.claude/CLAUDE.md
        if (!string.IsNullOrWhiteSpace(home)) AddFile(sections, Path.Combine(home, ".claude", "CLAUDE.md"));

        return new PrefixParts(variant, string.Join("\n\n", sections), repoMap?.Text ?? string.Empty, catalogText, typePrompt,
            ProjectRootLine(projectRoot));
    }

    /// <summary>
    ///     The prefix's variant part for a profile: the effective prompt text from <paramref name="prompts" /> (the shipped
    ///     text when null), trimmed; whitespace only becomes empty. When the session's shell tool,
    ///     <paramref name="shellTool" />, is not <c>Bash</c>, each <c>`Bash`</c> (with backticks) in the text names it instead.
    /// </summary>
    /// <exception cref="UnknownPromptException">The profile's variant resolves in no tier.</exception>
    /// <exception cref="PromptException">The variant's prompt file exists but cannot be read.</exception>
    public static string ResolveVariant(Profile profile, PromptLibrary? prompts = null, string shellTool = BashTool.Name)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(shellTool);
        var text = (prompts ?? PromptLibrary.BuiltIn).Resolve(profile.PromptVariant).Text.Trim();

        return shellTool == BashTool.Name ? text : text.Replace($"`{BashTool.Name}`", $"`{shellTool}`", StringComparison.Ordinal);
    }

    /// <summary>
    ///     The byte-stable project-root line (DW-112). The canonical root (full path, trailing separator trimmed) is
    ///     inserted verbatim, never escaped, because the path-taking tools need its exact bytes.
    /// </summary>
    private static string ProjectRootLine(string projectRoot)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));

        return $"The project root is `{root}`. `Read`, `Edit`, `Write`, `Delete` and `Symbols` take an absolute `file_path`; " +
               "for a project file, that is a path under this root. Never pass a relative path.";
    }

    private static void AddFile(List<string> sections, string path)
    {
        if (File.Exists(path))
        {
            var content = File.ReadAllText(path);
            if (!string.IsNullOrWhiteSpace(content)) sections.Add(content.Trim());
        }
    }
}

/// <summary>
///     Stable-prefix part texts, with optional frozen repository map and skill catalog. <see cref="ProjectRoot" /> is the
///     project-root line; it is last only so that positional construction stays source-compatible, and is joined second.
/// </summary>
public sealed record PrefixParts(
    string Variant,
    string Instructions,
    string RepoMap = "",
    string Catalog = "",
    string TypePrompt = "",
    string ProjectRoot = "");