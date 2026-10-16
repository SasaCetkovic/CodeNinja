namespace CodeNinja.Config;

/// <summary>Path rules shared across components (B10).</summary>
public static class ProjectPaths
{
    /// <summary>Whether paths compare ignoring case: on Windows only.</summary>
    public static readonly bool IgnoreCase = OperatingSystem.IsWindows();

    /// <summary>The platform's path comparer: ordinal, ignoring case on Windows.</summary>
    public static readonly StringComparer Comparer = IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>The platform's path comparison: ordinal, ignoring case on Windows.</summary>
    public static readonly StringComparison Comparison = IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    ///     <paramref name="path" /> relative to <paramref name="root" /> with <c>/</c> separators (as
    ///     <see cref="Path.GetRelativePath" /> computes it): empty for the root itself, null when the path is outside it.
    /// </summary>
    public static string? TryRelative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);

        if (relative == ".")
        {
            return string.Empty;
        }

        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relative.StartsWith("../", StringComparison.Ordinal))
        {
            return null;
        }

        return Path.DirectorySeparatorChar == '/' ? relative : relative.Replace(Path.DirectorySeparatorChar, '/');
    }
}
