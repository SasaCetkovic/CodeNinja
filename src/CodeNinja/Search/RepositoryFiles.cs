using System.Text;

namespace CodeNinja.Search;

public static class RepositoryFiles
{
    // Cap synthetic scope-pruning globs well below OS command-line limits; fall back to post-filtering if exceeded.
    private const int _MaxScopeGlobChars = 16_000;

    internal static List<string> BuildArguments(
        string discoveryRoot,
        string target,
        bool follow = false,
        bool respectIgnore = true,
        string? type = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(discoveryRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var argv = RipgrepRunner.BuildBaseArguments(respectIgnore);
        argv.AddRange(["--files", "--null"]);
        if (!string.IsNullOrEmpty(type))
        {
            argv.AddRange(["--type", type]);
        }

        if (follow)
        {
            argv.Add("--follow");
        }

        if (!respectIgnore && !ProjectPaths.Comparer.Equals(discoveryRoot, target))
        {
            // An explicit file bypasses --type. Walk only its immediate parent instead.
            argv.AddRange(["--max-depth", "1"]);
        }
        else if (ProjectPaths.TryRelative(discoveryRoot, target) is { Length: > 0 } relative &&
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

        // rg anchors !/... globs at its working directory. Keep both the walk and its paths relative to that root.
        argv.AddRange(["--", "."]);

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

                // globset treats the first ']' after '!' as literal, and doesn't interpret backslash escapes inside a class.
                var diverge = $"!/{prefix}{literal}[!{rune}]*";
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

    public static async Task<List<string>> DiscoverAsync(string projectRoot, string? scope, CancellationToken cancellationToken, bool respectIgnore = true)
    {
        var (files, _) = await DiscoverFilteredAsync(projectRoot, scope, respectIgnore, type: null, cancellationToken);
        files.Sort(StringComparer.Ordinal);
        return files;
    }

    // Grep and Glob also need the walk's status: an empty intersection after a partial listing is not a clean miss.
    internal static async Task<(List<string> Files, RipgrepResult Listing)> DiscoverFilteredAsync(
        string projectRoot,
        string? scope,
        bool respectIgnore,
        string? type,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        cancellationToken.ThrowIfCancellationRequested();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        var target = string.IsNullOrWhiteSpace(scope) ? root : Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope, root));
        EnsureWorkingDirectory(root);

        var fileScope = !Directory.Exists(target);

        // Only an explicit, ignore-aware scope needs to walk from an enclosing repository.
        var directory = fileScope ? Path.GetDirectoryName(target)! : target;
        if (!respectIgnore && ProjectPaths.TryRelative(root, directory) is { Length: > 0 } relative && relative.Split('/').Contains(".git", ProjectPaths.Comparer))
        {
            // Starting inside .git would bypass the walk's unconditional !.git/ exclusion.
            return ([], new RipgrepResult(1, string.Empty, string.Empty));
        }

        var discoveryRoot = respectIgnore && !string.IsNullOrWhiteSpace(scope) ? FindDiscoveryRoot(root, directory) : directory;

        if (!ProjectPaths.Comparer.Equals(discoveryRoot, root))
        {
            EnsureWorkingDirectory(discoveryRoot);
        }

        // Follow links only when the requested path itself goes through one, to preserve its alias.
        var follow = HasLinkAncestor(target, discoveryRoot, includeRoot: false);
        var argv = BuildArguments(discoveryRoot, target, follow, respectIgnore, type);
        var listing = await RipgrepRunner.RunAsync(argv, discoveryRoot, cancellationToken);
        if (listing.ExitCode >= 2)
        {
            ThrowOnListingFailure(listing, target, discoveryRoot);
        }

        // Grep and Glob need rg's component-wise --sort=path order, including across explicit file batches.
        var files = new List<string>();
        var seen = new HashSet<string>(ProjectPaths.Comparer);
        var links = follow ? new LinkAncestors(target) : null;
        foreach (var file in listing.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var absolute = Path.GetFullPath(file, discoveryRoot);
            if (IsInScope(absolute, target, fileScope) && links?.Has(absolute) != true && seen.Add(absolute))
            {
                files.Add(absolute);
            }
        }

        return (files, listing);
    }

    internal static void ThrowOnListingFailure(RipgrepResult listing, string target, string discoveryRoot)
    {
        var errors = listing.ErrorLines;
        for (var current = target;
             current is not null && IsWithin(current, discoveryRoot);
             current = Path.GetDirectoryName(current))
        {
            // Depending on the rg version, the path may be absolute, relative, or prefixed by './'.
            var relative = Path.GetRelativePath(discoveryRoot, current);
            foreach (var error in errors)
            {
                var message = error.StartsWith("rg: ", StringComparison.Ordinal) ? error[4..] : error;
                if (message.StartsWith(current + ": ", ProjectPaths.Comparison) ||
                    message.StartsWith(relative + ": ", ProjectPaths.Comparison) ||
                    message.StartsWith("." + Path.DirectorySeparatorChar + relative + ": ", ProjectPaths.Comparison))
                {
                    throw new SearchException(message);
                }
            }
        }

        // Only recoverable traversal errors may yield an empty listing; anything else (bad flag, crash) is a failure.
        if (!listing.StandardOutput.AsSpan().ContainsAnyExcept('\0') && !listing.HasOnlyTraversalErrors)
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

    private static string FindDiscoveryRoot(string projectRoot, string directory)
    {
        var root = IsWithin(directory, projectRoot) ? projectRoot : directory;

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
        // GetRelativePath folds case on macOS, even when the volume has distinct case-only siblings.
        return path.StartsWith(directory, ProjectPaths.Comparison) && ProjectPaths.TryRelative(directory, path) is not null;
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
