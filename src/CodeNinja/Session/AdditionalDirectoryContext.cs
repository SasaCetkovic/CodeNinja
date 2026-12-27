using System.Security;
using System.Text;
using CodeNinja.Hooks;

namespace CodeNinja.Session;

/// <summary>Send directory changes on the next user message to preserve the provider's cached system prompt.</summary>
public static class AdditionalDirectoryContext
{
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

    public static string BuildBlock(IReadOnlyList<string> activeDirectories, IReadOnlyList<string> loadInstructionsFor, bool toolHints = true)
    {
        ArgumentNullException.ThrowIfNull(activeDirectories);
        ArgumentNullException.ThrowIfNull(loadInstructionsFor);

        if (activeDirectories.Count == 0)
        {
            return "<cn-context kind=\"dirs\">\nNo additional directories are active in this session; only the project root is in the edit-mode write scope.\n</cn-context>";
        }

        var builder = new StringBuilder();
        builder.Append("<cn-context kind=\"dirs\">\n");
        builder.Append(toolHints
            ? "Additional directories in this session (writable in edit mode; Read, Edit, Write, Delete, Symbols and LSP take absolute paths under these directories as well as the project root):\n"
            : "Additional directories in this session (use absolute paths; the current mode and write scope still apply):\n");
        foreach (var dir in activeDirectories)
        {
            builder.Append("- ").Append(HookModels.EscapeContextTags(dir)).Append('\n');
        }

        var activeSet = new HashSet<string>(activeDirectories, StringComparer.Ordinal);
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
