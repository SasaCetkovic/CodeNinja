using System.Text;

namespace CodeNinja.Search;

public static class RepositoryFiles
{
    // Cap synthetic scope-pruning globs well below OS command-line limits; fall back to post-filtering if exceeded.
    private const int _MaxScopeGlobChars = 16_000;

    internal static List<string> BuildArguments(string discoveryRoot, string target, bool follow = false, bool respectIgnore = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(discoveryRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var argv = RipgrepRunner.BuildBaseArguments(respectIgnore);
        argv.AddRange(["--files", "--null"]);
        if (follow)
        {
            argv.Add("--follow");
        }

        if (ProjectPaths.TryRelative(discoveryRoot, target) is { Length: > 0 } relative &&
            TryBuildScopeGlobs(relative) is { } scopeGlobs)
        {
            var flag = ProjectPaths.IgnoreCase ? "--iglob" : "--glob";
            foreach (var glob in scopeGlobs)
            {
                argv.Add(flag);
                argv.Add(glob);
            }

            argv.Add("--glob");
            argv.Add("!.git/");
        }

        argv.AddRange(["--", discoveryRoot]);

        return argv;
    }

    // Exclude siblings so rg skips unrelated trees. A positive glob for the target would override ancestor ignore files.
    private static List<string>? TryBuildScopeGlobs(string relative)
    {
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var globs = new List<string>();
        var totalChars = 0;
        var prefix = new StringBuilder();
        var literal = new StringBuilder();

        foreach (var segment in segments)
        {
            literal.Clear();
            foreach (var rune in segment.EnumerateRunes())
            {
                if (rune.Value is '\0' or '\n' or '\r')
                {
                    return null;
                }

                var diverge = $"!/{prefix}{literal}[!{EscapeCharClass(rune)}]*";
                totalChars += diverge.Length + 8;
                if (totalChars > _MaxScopeGlobChars)
                {
                    return null;
                }

                globs.Add(diverge);

                // A differing-character glob misses shorter prefixes such as `s` when targeting `src`.
                if (literal.Length > 0)
                {
                    var shorter = $"!/{prefix}{literal}";
                    totalChars += shorter.Length + 8;
                    if (totalChars > _MaxScopeGlobChars)
                    {
                        return null;
                    }

                    globs.Add(shorter);
                }

                AppendGlobLiteral(literal, rune);
            }

            // The '?' keeps `src` itself while excluding siblings like `src2`.
            var longer = $"!/{prefix}{literal}?*";
            totalChars += longer.Length + 8;
            if (totalChars > _MaxScopeGlobChars)
            {
                return null;
            }

            globs.Add(longer);
            prefix.Append(literal);
            prefix.Append('/');
        }

        return globs;
    }

    private static void AppendGlobLiteral(StringBuilder builder, Rune rune)
    {
        if (rune.IsAscii && (char)rune.Value is '*' or '?' or '[' or ']' or '{' or '}' or '\\' or '!' or ',')
        {
            builder.Append('\\');
            builder.Append((char)rune.Value);
            return;
        }

        builder.Append(rune.ToString());
    }

    private static string EscapeCharClass(Rune rune)
    {
        if (rune.IsAscii && (char)rune.Value is '\\' or ']' or '-' or '^' or '!')
        {
            return "\\" + (char)rune.Value;
        }

        return rune.ToString();
    }

    public static async Task<List<string>> DiscoverAsync(
        string projectRoot,
        string? scope,
        CancellationToken cancellationToken,
        bool respectIgnore = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        cancellationToken.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(projectRoot);
        var target = string.IsNullOrWhiteSpace(scope) ? root : Path.GetFullPath(scope, root);
        EnsureWorkingDirectory(root);

        var fileScope = !Directory.Exists(target);

        // Only an explicit scope can require checking whether an enclosing repository ignores it.
        var discoveryRoot = string.IsNullOrWhiteSpace(scope)
            ? root
            : respectIgnore
                ? FindDiscoveryRoot(root, target, fileScope)
                : IsWithin(target, root)
                    ? root
                    : fileScope
                        ? Path.GetDirectoryName(target) ?? target
                        : target;

        // Follow links only when the requested path itself goes through one, to preserve its alias.
        var argv = BuildArguments(discoveryRoot, target, HasLinkAncestor(target, discoveryRoot, includeRoot: false), respectIgnore);
        var listing = await RipgrepRunner.RunAsync(argv, root, cancellationToken);
        if (listing.ExitCode >= 2)
        {
            ThrowOnListingFailure(listing, target, discoveryRoot);
        }

        // An unrelated directory can fail traversal after rg has produced useful records.
        var files = new HashSet<string>(ProjectPaths.Comparer);
        var links = new LinkAncestors(target);
        foreach (var file in listing.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var absolute = Path.GetFullPath(file, root);
            if (IsInScope(absolute, target, fileScope) && !links.Has(absolute))
            {
                files.Add(absolute);
            }
        }

        return files.Order(StringComparer.Ordinal).ToList();
    }

    private static void ThrowOnListingFailure(RipgrepResult listing, string target, string discoveryRoot)
    {
        for (var current = target;
             current is not null && IsWithin(current, discoveryRoot);
             current = Path.GetDirectoryName(current))
        {
            var scopeError = listing.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(error => error.StartsWith("rg: " + current + ": ", StringComparison.Ordinal) ||
                                         error.StartsWith(current + ": ", StringComparison.Ordinal));

            if (scopeError is not null)
            {
                throw new SearchException(new RipgrepResult(2, string.Empty, scopeError).FirstErrorLine);
            }
        }

        // Only recoverable traversal errors may yield an empty listing; anything else (bad flag, crash) is a failure.
        var errors = listing.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (listing.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).Length == 0 &&
            !errors.All(error => error.Contains("(os error ", StringComparison.Ordinal)))
        {
            throw new SearchException(listing.FirstErrorLine);
        }
    }

    private static bool IsInScope(string path, string target, bool fileScope)
    {
        return fileScope ? ProjectPaths.Comparer.Equals(path, target) : IsWithin(path, target);
    }

    // A bad working directory would otherwise look like a failure to start rg.
    private static void EnsureWorkingDirectory(string root)
    {
        if (!Directory.Exists(root))
        {
            throw new SearchException($"path does not exist: {root}");
        }

        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
            _ = entries.MoveNext();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new SearchException($"cannot access path: {root}");
        }
    }

    private static string FindDiscoveryRoot(string projectRoot, string scope, bool fileScope)
    {
        var directory = fileScope ? Path.GetDirectoryName(scope)! : scope;
        var root = IsWithin(scope, projectRoot) ? projectRoot : directory;

        // An explicit ignored directory overrides walker filtering at the starting point. Start outside
        // every enclosing ignore/repository context so exclusions of ancestor directories still apply.
        for (var ancestor = directory; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
        {
            if (IsWithin(root, ancestor) &&
                (Directory.Exists(Path.Combine(ancestor, ".git")) || File.Exists(Path.Combine(ancestor, ".git")) ||
                 File.Exists(Path.Combine(ancestor, ".gitignore")) || File.Exists(Path.Combine(ancestor, ".ignore")) ||
                 File.Exists(Path.Combine(ancestor, ".rgignore"))))
            {
                root = ancestor;
            }
        }

        return root;
    }

    private static bool IsWithin(string path, string directory)
    {
        return ProjectPaths.TryRelative(directory, path) is not null;
    }

    internal static bool HasLinkAncestor(string scope, string root, bool includeRoot = true)
    {
        for (var current = scope;
             current is not null && ProjectPaths.TryRelative(root, current) is { } relative;
             current = Path.GetDirectoryName(current))
        {
            if (!includeRoot && relative.Length == 0)
            {
                break;
            }

            if (IsLink(current))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Missing or unreadable scopes are handled by retrieval, without suppressing cancellation.
            return false;
        }
    }

    // Cache directory checks to avoid a stat per ancestor for every file.
    private sealed class LinkAncestors(string root)
    {
        private readonly Dictionary<string, bool> _directories = new(ProjectPaths.Comparer);
        private readonly List<string> _visited = [];

        public bool Has(string file)
        {
            _visited.Clear();
            var found = IsWithin(file, root) && !ProjectPaths.Comparer.Equals(file, root) &&
                        (IsLink(file) || HasLinkDirectory(Path.GetDirectoryName(file)));

            // Every directory walked through leads to the same answer from there on up.
            foreach (var directory in _visited)
            {
                _directories[directory] = found;
            }

            return found;
        }

        private bool HasLinkDirectory(string? directory)
        {
            for (var current = directory;
                 current is not null && IsWithin(current, root);
                 current = Path.GetDirectoryName(current))
            {
                if (_directories.TryGetValue(current, out var known))
                {
                    return known;
                }

                if (ProjectPaths.Comparer.Equals(current, root))
                {
                    return false;
                }

                _visited.Add(current);

                if (IsLink(current))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
