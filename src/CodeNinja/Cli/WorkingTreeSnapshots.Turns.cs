using System.Security.Cryptography;

namespace CodeNinja.Cli;

internal sealed record TurnImage(string Hash, int Mode, string Stamp);
internal sealed record TurnTree(Dictionary<string, TurnImage> Files, Dictionary<string, string> Excluded)
{
    // Missing files have no inode. Bind their absence to the actual containing directories, not just the names.
    public Dictionary<string, string> Directories { get; init; } = new(StringComparer.Ordinal);

    internal string? Exclusion(string path)
    {
        while (true)
        {
            if (Excluded.TryGetValue(path, out var reason)) return reason;
            var slash = path.LastIndexOf('/');
            if (slash < 0) return null;
            path = path[..slash];
        }
    }
}

internal sealed record TurnWorkspace(string Identity, TurnTree Tree, Dictionary<string, byte[]> Objects);

public static partial class WorkingTreeSnapshots
{
    // Raw working bytes, independent of Git object formats, clean filters, CRLF conversion and the user's index.
    internal const int MaxTurnFile = 8 * 1024 * 1024;
    private const int _MaxWorkspace = 128 * 1024 * 1024;
    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static async Task<string> TurnIdentityAsync(string root, PassiveGit view, CancellationToken ct)
    {
        if (ProjectTrust.Canonical(root) != root || TurnNode.Inspect(root) is not { Directory: true } dir ||
            TurnNode.Inspect(Path.Combine(root, ".git")) is not ({ Directory: true } or { Regular: true }))
        {
            throw new IOException("Turn snapshots require a Git worktree with a safe root.");
        }
        var probe = await RunGitAsync(root, "rev-parse", ["rev-parse", "--path-format=absolute", "--show-toplevel",
            "--absolute-git-dir", "--git-common-dir"], null, _gitTimeout, ct);
        var parts = probe.Stdout.ReplaceLineEndings("\n").Split('\n');
        if (probe.ExitCode != 0 || parts is not [var top, var gitDir, var commonDir, ""] ||
            !Path.IsPathFullyQualified(top) || !Path.IsPathFullyQualified(gitDir) || !Path.IsPathFullyQualified(commonDir) ||
            !ProjectPaths.Comparer.Equals(Path.GetFullPath(top), root)) throw new IOException("Cannot verify Git worktree identity.");
        var git = Path.GetFullPath(gitDir);
        var common = Path.GetFullPath(commonDir);
        var head = Path.Combine(git, "HEAD");
        if (git != ProjectTrust.Canonical(git) || common != ProjectTrust.Canonical(common) ||
            ProjectPaths.TryRelative(root, git) is not (null or ".git") || ProjectPaths.TryRelative(root, common) is not (null or ".git") ||
            TurnNode.Inspect(git) is not { Directory: true } metadata || TurnNode.Inspect(common) is not { Directory: true } shared ||
            TurnNode.Inspect(Path.Combine(git, "index.lock")) != null || TurnNode.Inspect(head + ".lock") != null ||
            TurnNode.Inspect(head) is not { Regular: true, Size: < 4096 })
        {
            throw new IOException("Cannot verify Git worktree metadata.");
        }
        view.PrepareIgnore(common);
        return $"{root}\n{dir.Id}\n{git}\n{metadata.Id}\n{common}\n{shared.Id}\n{Digest(File.ReadAllBytes(head))}";
    }

    internal static bool SafeRelative(string path) => path.Length is > 0 and <= 4096 && path.AsSpan().Count('/') < 128 &&
        !path.Any(c => c is '\\' or ':' or '\ufffd' || char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) &&
        path.Split('/').All(p => p is not ("" or "." or "..") && !p.EndsWith(' ') && !p.EndsWith('.') &&
            !p.Equals(".git", StringComparison.OrdinalIgnoreCase) && !p.Equals("git~1", StringComparison.OrdinalIgnoreCase) &&
            (!OperatingSystem.IsWindows() || SafeWindowsName(p)));

    private static bool SafeWindowsName(string name)
    {
        if (name.AsSpan().ContainsAny("<>\"|?*")) return false;
        // Devices are reserved even before an extension, including the superscript port aliases.
        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return false;
        return !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }

    internal static bool SensitivePath(SensitiveFiles sensitive, string path)
    {
        // Check the raw prefix first: NFC can compose its last letter with a following accent.
        if (BuiltInSensitivePath(path) || sensitive.IsSensitiveForCheckpoint(path)) return true;
        if (OperatingSystem.IsMacOS())
        {
            var alias = CheckpointNames.Alias(path);
            if (alias != path && BuiltInSensitivePath(alias)) return true;
        }
        var slash = path.LastIndexOf('/');
        return slash >= 0 && SensitivePath(sensitive, path[..slash]);
    }

    private static bool BuiltInSensitivePath(string path)
    {
        // SessionChat stores messages, questions and cursor updates here. Its .gitignore may be user-supplied.
        if (path.Equals(".codeninja/chats", StringComparison.OrdinalIgnoreCase)) return true;
        var name = Path.GetFileName(path).ToLowerInvariant();
        return name is ".ssh" or ".aws" or ".gnupg" or ".netrc" or ".mcp.json" or "credentials" or "credentials.json" or "auth.json" or ".npmrc" ||
            name.StartsWith(".env", StringComparison.Ordinal) || name.StartsWith("id_", StringComparison.Ordinal) ||
            name.StartsWith("secrets.", StringComparison.Ordinal) || Path.GetExtension(name) is ".pem" or ".key" or ".p12" or ".pfx" ||
            (path.StartsWith(".codeninja/", StringComparison.OrdinalIgnoreCase) || path.StartsWith(".claude/", StringComparison.OrdinalIgnoreCase)) &&
            name.StartsWith("settings", StringComparison.Ordinal);
    }

    // Validate every component before the next lookup, including missing targets (deleted files).
    internal static TurnNode? CheckPath(string root, string path, SensitiveFiles sensitive, bool allowMissingParents = false,
        IReadOnlyDictionary<string, string>? directories = null)
    {
        if (!SafeRelative(path) || ProjectTrust.Canonical(root) != root) throw new IOException($"Unsafe path: {path}.");
        if (SensitivePath(sensitive, path)) throw new IOException($"Sensitive path: {path}.");
        if (directories != null && (TurnNode.Inspect(root) is not { Directory: true } workspace ||
                                    directories.GetValueOrDefault(string.Empty) != workspace.Id))
            throw new IOException($"Workspace changed: {path}.");
        var parent = root;
        var relative = string.Empty;
        foreach (var part in path.Split('/'))
        {
            relative = relative.Length == 0 ? part : relative + "/" + part;
            if (TurnNode.Inspect(Path.Combine(parent, ".gitignore")) is { Regular: false }) throw new IOException("Unsafe .gitignore.");
            parent = Path.Combine(parent, part);
            var node = TurnNode.Inspect(parent);
            if (relative == path && node is null or { Regular: true }) return node;
            if (allowMissingParents && node is null) return null;
            if (relative == path || node is not { Directory: true } dir || TurnNode.Inspect(Path.Combine(parent, ".git")) != null)
            {
                throw new IOException($"Unsafe, missing or nested path: {path}.");
            }
            if (directories != null && directories.GetValueOrDefault(relative) != dir.Id)
                throw new IOException($"Directory changed: {path}.");
        }
        throw new IOException("Empty file path.");
    }

    internal static async Task<TurnWorkspace> CaptureTurnAsync(string root, SensitiveFiles sensitive, CancellationToken ct)
    {
        using var view = new PassiveGit();
        var identity = await TurnIdentityAsync(root, view, ct);
        var tree = new TurnTree(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        var bytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var folders = new List<string> { root };
        var total = 0L;
        var count = 0;
        // Batch ignore checks per depth, pruning ignored directories without walking their contents.
        while (folders.Count != 0)
        {
            var candidates = new Dictionary<string, TurnNode>(StringComparer.Ordinal);
            foreach (var folder in folders)
            {
                ct.ThrowIfCancellationRequested();
                if (TurnNode.Inspect(folder) is not { Directory: true } directory ||
                    TurnNode.Inspect(Path.Combine(folder, ".gitignore")) is { Regular: false })
                    throw new IOException("Unsafe directory or ignore file.");
                if (folder == root) tree.Directories.Add(string.Empty, directory.Id);
                else if (ProjectPaths.TryRelative(root, folder) is not { } relative ||
                         tree.Directories.GetValueOrDefault(relative) != directory.Id || TurnNode.Inspect(Path.Combine(folder, ".git")) != null)
                    throw new IOException("Directory changed during capture.");
                foreach (var full in Directory.EnumerateFileSystemEntries(folder))
                {
                    if (Path.GetFileName(full).Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                    if (++count > 100_000) throw new IOException("Turn snapshot path limit exceeded.");
                    var path = ProjectPaths.TryRelative(root, full) ?? throw new IOException("Path outside the project.");
                    if (!SafeRelative(path)) tree.Excluded[path] = "unrepresentable name";
                    else if (SensitivePath(sensitive, path)) tree.Excluded[path] = "sensitive";
                    else if (TurnNode.Inspect(full) is not { } node) throw new IOException($"File disappeared: {path}.");
                    else if (!node.Regular && !node.Directory) tree.Excluded[path] = "link or special file";
                    else if (node.Directory && TurnNode.Inspect(Path.Combine(full, ".git")) != null) tree.Excluded[path] = "nested repository";
                    else if (node.Regular && node.Size > MaxTurnFile) tree.Excluded[path] = "over 8 MiB";
                    else candidates.Add(path, node);
                }
            }
            var ignored = await view.IgnoredAsync(root, candidates.Keys, ct);
            if (ignored.Any(p => !candidates.ContainsKey(p))) throw new IOException("Unrepresentable ignore output.");
            folders.Clear();
            foreach (var (path, node) in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var full = Path.Combine(root, path);
                if (ignored.Contains(path)) tree.Excluded[path] = "ignored";
                else if (node.Directory)
                {
                    tree.Directories.Add(path, node.Id);
                    folders.Add(full);
                }
                else
                {
                    if ((total += node.Size) > _MaxWorkspace) throw new IOException("Turn snapshot exceeds 128 MiB.");
                    if (TurnNode.Inspect(full) != node) throw new IOException($"File changed during capture: {path}.");
                    var data = File.ReadAllBytes(full);
                    if (data.Length != node.Size || TurnNode.Inspect(full) != node) throw new IOException($"Unstable file: {path}.");
                    var hash = Digest(data);
                    bytes.TryAdd(hash, data);
                    tree.Files.Add(path, new TurnImage(hash, node.Mode, node.Stamp));
                }
            }
        }
        return new TurnWorkspace(identity, tree, bytes);
    }
}
