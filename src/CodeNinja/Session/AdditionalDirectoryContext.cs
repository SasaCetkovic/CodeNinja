using System.Security;
using System.Text;
using CodeNinja.Hooks;

namespace CodeNinja.Session;

/// <summary>
///     Builds the <c>&lt;cn-context kind="dirs"&gt;</c> block announcing a session's additional working directories and
///     loading <c>AGENTS.md</c> (or <c>CLAUDE.md</c> when there is no <c>AGENTS.md</c>) from newly added directories.
///     Delivered on the next user message so the system prompt prefix stays byte-stable and the provider cache stays warm.
/// </summary>
public static class AdditionalDirectoryContext
{
    /// <summary>
    ///     Reads <c>AGENTS.md</c>, or <c>CLAUDE.md</c> when there is no <c>AGENTS.md</c>, directly inside
    ///     <paramref name="directory" />. Returns null when neither exists, is unreadable or is whitespace-only.
    /// </summary>
    public static (string FilePath, string Content)? ReadInstructions(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var agents = Path.Combine(directory, "AGENTS.md");
        var path = File.Exists(agents) ? agents : Path.Combine(directory, "CLAUDE.md");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var content = File.ReadAllText(path);

            return string.IsNullOrWhiteSpace(content) ? null : (path, content.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Builds the <c>&lt;cn-context kind="dirs"&gt;</c> block for <paramref name="activeDirectories" />, loading
    ///     <c>AGENTS.md</c>/<c>CLAUDE.md</c> only for directories in <paramref name="loadInstructionsFor" /> that are active.
    ///     Every path and instruction body is escaped through <see cref="HookModels.EscapeContextTags" />.
    /// </summary>
    public static string BuildBlock(IReadOnlyList<string> activeDirectories, IReadOnlyList<string> loadInstructionsFor)
    {
        ArgumentNullException.ThrowIfNull(activeDirectories);
        ArgumentNullException.ThrowIfNull(loadInstructionsFor);

        if (activeDirectories.Count == 0)
        {
            return "<cn-context kind=\"dirs\">\nNo additional directories are active in this session; only the project root is in the edit-mode write scope.\n</cn-context>";
        }

        var builder = new StringBuilder();
        builder.Append("<cn-context kind=\"dirs\">\n");
        builder.Append("Additional directories in this session (writable in edit mode; Read, Edit, Write, Delete, Symbols and LSP take absolute paths under these directories as well as the project root):\n");
        foreach (var dir in activeDirectories)
        {
            builder.Append("- ").Append(HookModels.EscapeContextTags(dir)).Append('\n');
        }

        var activeSet = new HashSet<string>(activeDirectories, ProjectPaths.Comparer);
        foreach (var dir in loadInstructionsFor)
        {
            if (!activeSet.Contains(dir) || ReadInstructions(dir) is not var (filePath, content))
            {
                continue;
            }

            builder.Append("\nInstructions from ")
                .Append(HookModels.EscapeContextTags(filePath))
                .Append(":\n")
                .Append(HookModels.EscapeContextTags(content))
                .Append('\n');
        }

        builder.Append("</cn-context>");

        return builder.ToString();
    }
}
