using System.Diagnostics.CodeAnalysis;
using System.Security;

namespace CodeNinja.Config;

/// <summary>
///     Path resolution, validation and comparison for additional working directories (<c>--add-dir</c> and <c>/add-dir</c>).
/// </summary>
public static class AdditionalDirectoryPaths
{
    /// <summary>
    ///     Resolves <paramref name="rawPath" /> against <paramref name="baseDirectory" />, expanding a leading <c>~</c> or
    ///     <c>~/</c> (<c>~\</c> on Windows) against <paramref name="userHome" /> (or the process user profile when null),
    ///     without requiring the directory to exist on disk.
    /// </summary>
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
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded, baseDirectory));
            error = null;

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            error = $"invalid directory path '{DisplayText.Safe(rawPath)}': {DisplayText.OneLine(ex.Message)}";

            return false;
        }
    }

    /// <summary>
    ///     Resolves <paramref name="rawPath" /> like <see cref="TryResolve" /> and verifies that it names an existing
    ///     directory (not a file and not missing).
    /// </summary>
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

    /// <summary>Canonical form of an already-resolved directory path: full path with trailing separator trimmed.</summary>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    /// <summary>
    ///     Normalizes and deduplicates <paramref name="directories" /> in order (using <see cref="ProjectPaths.Comparer" />),
    ///     omitting any entry equal to <paramref name="excludeProjectRoot" />.
    /// </summary>
    public static List<string> Deduplicate(IEnumerable<string> directories, string? excludeProjectRoot = null)
    {
        ArgumentNullException.ThrowIfNull(directories);
        var root = string.IsNullOrWhiteSpace(excludeProjectRoot) ? null : Normalize(excludeProjectRoot);
        var seen = new HashSet<string>(ProjectPaths.Comparer);
        var result = new List<string>();
        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            var normalized = Normalize(dir);
            if (root is not null && ProjectPaths.Comparer.Equals(normalized, root))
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

    /// <summary>Whether two directory lists contain the same paths in the same order under <see cref="ProjectPaths.Comparer" />.</summary>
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
            if (!ProjectPaths.Comparer.Equals(left[i], right[i]))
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
