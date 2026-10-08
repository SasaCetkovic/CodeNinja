namespace CodeNinja.Search;

/// <summary>
///     The single ignore-respecting repository file discovery policy (AD-11), shared by search, symbol lookup and
///     the repository map. Traversal errors outside the requested scope keep healthy records; an error on the scope
///     itself (or an ancestor up to the discovery root) is a <see cref="SearchException" />. Process-launch failures
///     and cancellation propagate from <see cref="RipgrepRunner" />.
/// </summary>
public static class RepositoryFiles
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>Pinned ignore-respecting flags, then <c>--files --null</c>, optional <c>--follow</c>, and the root.</summary>
    public static List<string> BuildArguments(string discoveryRoot, bool follow = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(discoveryRoot);
        var argv = RipgrepRunner.BuildBaseArguments(true);
        argv.AddRange(["--files", "--null"]);
        if (follow) argv.Add("--follow");
        argv.AddRange(["--", discoveryRoot]);

        return argv;
    }

    /// <summary>
    ///     Lists eligible files under <paramref name="scope" /> (the whole project root when null; relative scopes
    ///     resolve against it) as absolute, deduplicated, ordinal-sorted paths.
    /// </summary>
    public static async Task<List<string>> DiscoverAsync(string projectRoot, string? scope,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        cancellationToken.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(projectRoot);
        var target = string.IsNullOrWhiteSpace(scope) ? root : Path.GetFullPath(scope, root);
        EnsureWorkingDirectory(root);

        var fileScope = !Directory.Exists(target);

        // Whole-repository listings start at the project root, as before; climbing to an enclosing repository
        // (e.g. a dotfiles repo in the home directory) is only needed when an explicit scope may itself be ignored.
        var discoveryRoot = string.IsNullOrWhiteSpace(scope) ? root : FindDiscoveryRoot(root, target, fileScope);

        // Ordinary discovery never follows links. Explicit link scopes need their lexical alias paths listed.
        var argv = BuildArguments(discoveryRoot, HasLinkAncestor(target, discoveryRoot, false));
        var listing = await RipgrepRunner.RunAsync(argv, root, cancellationToken).ConfigureAwait(false);
        if (listing.ExitCode >= 2)
        {
            for (var current = target;
                 current is not null && IsWithin(current, discoveryRoot);
                 current = Path.GetDirectoryName(current))
            {
                var scopeError = listing.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(error => error.StartsWith("rg: " + current + ": ", StringComparison.Ordinal) ||
                                             error.StartsWith(current + ": ", StringComparison.Ordinal));

                if (scopeError is not null)
                    throw new SearchException(new RipgrepResult(2, string.Empty, scopeError).FirstErrorLine);
            }

            // Only recoverable traversal errors may yield an empty listing; anything else (bad flag, crash) is a failure.
            var errors = listing.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (listing.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).Length == 0 &&
                !errors.All(error => error.Contains("(os error ", StringComparison.Ordinal)))
                throw new SearchException(listing.FirstErrorLine);
        }

        // Traversal may fail in an unrelated directory after producing useful records. Keep those records;
        // process launch failures and cancellation still propagate from the runner.
        var files = new HashSet<string>(PathComparer);
        foreach (var file in listing.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var absolute = Path.GetFullPath(file, root);
            if ((fileScope ? PathComparer.Equals(absolute, target) : IsWithin(absolute, target)) &&
                !HasLinkAncestor(absolute, target, false)) files.Add(absolute);
        }

        return files.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The backend runs in the project root, so a missing or unenterable root is a clean scope error.</summary>
    private static void EnsureWorkingDirectory(string root)
    {
        if (!Directory.Exists(root)) throw new SearchException($"path does not exist: {root}");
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
            if (IsWithin(root, ancestor) &&
                (Directory.Exists(Path.Combine(ancestor, ".git")) || File.Exists(Path.Combine(ancestor, ".git")) ||
                 File.Exists(Path.Combine(ancestor, ".gitignore")) || File.Exists(Path.Combine(ancestor, ".ignore")) ||
                 File.Exists(Path.Combine(ancestor, ".rgignore"))))
                root = ancestor;

        return root;
    }

    private static bool IsWithin(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);

        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." &&
                                   !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private static bool HasLinkAncestor(string scope, string root, bool includeRoot = true)
    {
        for (var current = scope;
             current is not null && IsWithin(current, root);
             current = Path.GetDirectoryName(current))
        {
            if (!includeRoot && PathComparer.Equals(current, root)) break;
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Missing or unreadable scopes are handled by retrieval, without suppressing cancellation.
            }
        }

        return false;
    }
}