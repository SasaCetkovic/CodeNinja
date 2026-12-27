using System.Diagnostics.CodeAnalysis;

namespace CodeNinja.Config;

public static class AdditionalDirectoryPaths
{
    public static bool TryResolve(
        string? rawPath,
        string baseDirectory,
        string? userHome,
        [NotNullWhen(true)] out string? fullPath,
        [NotNullWhen(false)] out string? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        fullPath = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Directory path cannot be empty.";

            return false;
        }

        var expanded = ExpandHome(rawPath, userHome);
        try
        {
            // Pin the grant's physical identity for the prompt, write scope and saved directory history.
            fullPath = ProjectTrust.Canonical(Path.GetFullPath(expanded, baseDirectory));
            error = null;

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException || AtomicFile.IsFileSystemFailure(ex))
        {
            error = $"invalid directory path '{DisplayText.Safe(rawPath)}': {DisplayText.OneLine(ex.Message)}";

            return false;
        }
    }

    public static bool TryResolveExisting(
        string? rawPath,
        string baseDirectory,
        string? userHome,
        [NotNullWhen(true)] out string? fullPath,
        [NotNullWhen(false)] out string? error)
    {
        if (!TryResolve(rawPath, baseDirectory, userHome, out fullPath, out error))
        {
            return false;
        }

        if (File.Exists(fullPath))
        {
            error = $"not a directory: {DisplayText.Safe(fullPath)}";
            fullPath = null;

            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            error = $"directory does not exist: {DisplayText.Safe(fullPath)}";
            fullPath = null;

            return false;
        }

        return true;
    }

    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static List<string> Deduplicate(IEnumerable<string> directories, string? excludeProjectRoot = null)
    {
        ArgumentNullException.ThrowIfNull(directories);
        // Entries are pinned physical names. Never re-resolve them (a link may have changed)
        // or fold case, even on Windows. The primary root may still have its display spelling.
        string? root = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var normalized = Normalize(dir);
            if (!string.IsNullOrWhiteSpace(excludeProjectRoot) && normalized == (root ??= ProjectTrust.Canonical(excludeProjectRoot)))
            {
                continue;
            }

            if (seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    public static bool SequenceEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }

    private static string ExpandHome(string path, string? userHome)
    {
        if (!path.StartsWith('~'))
        {
            return path;
        }

        var home = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHome;

        if (string.IsNullOrWhiteSpace(home))
        {
            return path;
        }

        if (path == "~")
        {
            return home;
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) ||
            (OperatingSystem.IsWindows() && path.StartsWith("~\\", StringComparison.Ordinal)))
        {
            return Path.Combine(home, path[2..]);
        }

        return path;
    }
}
