namespace CodeNinja.Cli;

// Metadata only. None of these names are substituted into a tool call or used to grant access.
internal sealed record MutationTarget(string PathName, string? Relative, string VersionName, TurnNode? Node, bool Resolved, string[] Keys, string[] Traversal)
{
    internal static string CanonicalRoot(string root)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        try { return ProjectTrust.Canonical(full); }
        catch (Exception ex) when (Unavailable(ex)) { return full; }
    }

    internal static MutationTarget Inspect(string root, string path, bool delete)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };
        var traversal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var physical = path;
        try
        {
            keys.Add(CheckpointNames.Alias(path));
            physical = Resolve(path, delete, traversal);
            var alias = CheckpointNames.Alias(physical);
            keys.Add(alias);
            var node = TurnNode.Inspect(physical);
            if (node != null) keys.Add(ObjectKey(node.Value));
            return new(physical, ProjectPaths.TryRelative(root, physical), alias, node, true, [.. keys], [.. traversal]);
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            // Unsupported metadata still leaves lexical exclusion, never provenance.
            keys.Add(physical);
            return new(physical, null, physical, null, false, [.. keys], [.. traversal]);
        }
    }

    // Resolve one hop at a time: ResolveLinkTarget(true) would skip entries that Delete can unlink.
    // Walk Unix link text before collapsing '..', since a preceding component can itself be a link.
    private static string Resolve(string path, bool delete, HashSet<string> traversal)
    {
        var current = Path.GetPathRoot(path)!;
        var parts = new Stack<string>(Components(path[current.Length..]).Reverse());
        var links = 0;
        while (parts.TryPop(out var part))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var entry = Path.Combine(current, part);
            if (delete && parts.Count == 0) return Path.Combine(ProjectTrust.Canonical(current), part);
            var info = new FileInfo(entry);
            if (info.LinkTarget is not { } raw)
            {
                if (parts.Count != 0 && (int)info.Attributes == -1)
                {
                    // A directory link may already have been unlinked by a still-active Delete.
                    traversal.Add(CheckpointNames.Alias(Path.Combine(ProjectTrust.Canonical(current), part)));
                    return ProjectTrust.Canonical(Path.Combine([entry, .. parts]));
                }
                current = entry;
                continue;
            }

            traversal.Add(CheckpointNames.Alias(Path.Combine(ProjectTrust.Canonical(current), part)));
            if (++links > 40) throw new IOException("Cannot resolve file links.");
            var target = OperatingSystem.IsWindows()
                ? info.ResolveLinkTarget(false)?.FullName ?? throw new IOException("Cannot resolve file link.")
                : raw;
            if (Path.GetPathRoot(target) is { Length: > 0 } root)
            {
                current = root;
                target = target[root.Length..];
            }
            foreach (var component in Components(target).Reverse()) parts.Push(component);
        }
        return ProjectTrust.Canonical(current);

        static IEnumerable<string> Components(string value) => value.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
    }

    internal IEnumerable<string> ObservedKeys() => Keys.Concat(Traversal);

    // Writes change the referent, not the symlinks used to reach it. Delete stops at the leaf entry.
    internal IEnumerable<string> VersionKeys()
    {
        yield return VersionName;
        if (Node is { } node) yield return ObjectKey(node);
    }

    private static string ObjectKey(TurnNode node) => "id:" + node.Id;

    private static bool Unavailable(Exception ex) => AtomicFile.IsFileSystemFailure(ex) ||
        ex is ArgumentException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;
}
