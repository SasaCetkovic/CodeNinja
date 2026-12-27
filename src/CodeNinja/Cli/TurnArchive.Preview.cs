using System.Text;
using CodeNinja.Session;
using static CodeNinja.Cli.WorkingTreeSnapshots;

namespace CodeNinja.Cli;

internal sealed record TurnChange(string Path, TurnImage? Before, TurnImage? After)
{
    internal bool NetChange => Before?.Hash != After?.Hash || Before?.Mode != After?.Mode;
    internal string Kind => Before == null ? "added" : After == null ? "removed" : "changed";
}

internal sealed record TurnPreview(int First, int Last, string Identity, List<string> Hashes, List<TurnChange> Targets,
    HashSet<string> Excluded, Dictionary<string, string> Conflicts, List<string> Lines)
{
    internal IReadOnlyDictionary<string, string> Directories { get; set; } = new Dictionary<string, string>();
}

internal sealed partial class TurnArchive
{
    internal async Task<TurnPreview> PreviewAsync(ConversationTurns history, int first, int last, CancellationToken ct, bool render = true)
    {
        if (history.Source != source || first < 1 || last < first || last > history.Turns.Count)
            throw new IOException("Invalid turn selection.");
        CheckFolder(create: false);
        using var view = new PassiveGit();
        var identity = await TurnIdentityAsync(root, view, ct);
        var preview = new TurnPreview(first, last, identity, [], [], [], [], []);
        var reported = new HashSet<(string Path, string Reason)>();
        void Conflict(string path, string reason)
        {
            if (!reported.Add((path, reason))) return;
            if (!preview.Conflicts.TryAdd(path, reason)) preview.Conflicts[path] += "; " + reason;
        }

        var targets = new Dictionary<string, TurnChange>(StringComparer.Ordinal);
        var gaps = new HashSet<string>(StringComparer.Ordinal);
        var unverifiedRewrites = new HashSet<string>(StringComparer.Ordinal);
        var excludedPaths = new TurnTree([], []);
        TurnTree? previous = null;
        for (var number = first; number <= last; number++)
        {
            ct.ThrowIfCancellationRequested();
            var (manifest, hash) = Load(history, history.Turns[number - 1]);
            if (manifest.Identity != identity) throw new IOException("The Git worktree changed since capture.");
            preview.Hashes.Add(hash);
            foreach (var (path, reason) in manifest.Before.Excluded.Concat(manifest.After.Excluded))
            {
                excludedPaths.Excluded[path] = reason;
                preview.Excluded.Add($"{path} ({reason})");
            }
            if (previous != null)
            {
                // Compare *all* neighboring trees, including paths not first touched until a later interval.
                foreach (var path in previous.Files.Keys.Union(manifest.Before.Files.Keys))
                {
                    if (previous.Files.GetValueOrDefault(path) != manifest.Before.Files.GetValueOrDefault(path)) gaps.Add(path);
                }
                foreach (var path in previous.Directories.Keys.Union(manifest.Before.Directories.Keys))
                {
                    if (previous.Directories.GetValueOrDefault(path) != manifest.Before.Directories.GetValueOrDefault(path))
                        excludedPaths.Excluded[path] = "directory gap";
                }
            }
            // Write can create new directories. It cannot replace or remove an existing one.
            foreach (var (path, id) in manifest.Before.Directories)
            {
                if (manifest.After.Directories.GetValueOrDefault(path) != id) excludedPaths.Excluded[path] = "directory changed";
            }
            previous = manifest.After;
            preview.Directories = manifest.After.Directories;
            if (render) preview.Lines.Add($"Turn {number}:");
            foreach (var change in Revisions(manifest).OrderBy(c => c.Path, StringComparer.Ordinal))
            {
                var path = change.Path;
                // An identical rewrite needs no patch or new blob. Only an observed write can advance
                // a target's expected stamp; remember unobserved gaps even before its first real edit.
                var verified = manifest.Verified.Contains(path);
                if (!change.NetChange)
                {
                    if (!verified) unverifiedRewrites.Add(path);
                    if (!verified || !targets.ContainsKey(path)) continue;
                }
                if (!SafeRelative(path) || manifest.Before.Exclusion(path) != null || manifest.After.Exclusion(path) != null)
                {
                    Conflict(path, "coverage changed or unsafe path");
                    continue;
                }
                if (!verified) Conflict(path, "ambiguous ownership");
                if (targets.TryGetValue(path, out var earlier))
                {
                    if (earlier.After != change.Before) gaps.Add(path);
                    targets[path] = earlier with { After = change.After };
                }
                else targets.Add(path, change);
                if (!change.NetChange) continue;
                if (render) preview.Lines.Add($"  {change.Kind} {path}");
                if (SensitivePath(sensitive, path))
                {
                    Conflict(path, "now sensitive");
                    continue;
                }
                var before = ReadObject(change.Before);
                var after = ReadObject(change.After);
                if (render) Render(change, before, after, preview.Lines);
            }
        }
        if (TurnNode.Inspect(Recovery) != null) Conflict(Recovery, "unresolved recovery journal");
        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ignoreChecks = new List<string>();
        foreach (var change in targets.Values.OrderBy(c => c.Path, StringComparer.Ordinal))
        {
            var path = change.Path;
            preview.Targets.Add(change);
            if (unverifiedRewrites.Contains(path)) Conflict(path, "ambiguous ownership");
            if (gaps.Contains(path)) Conflict(path, "gap between checkpoints");
            if (excludedPaths.Exclusion(path) is { } reason) Conflict(path, reason);
            if (!aliases.Add(CheckpointNames.Alias(path))) Conflict(path, "ambiguous path alias");
            try
            {
                var node = CheckPath(root, path, sensitive, directories: preview.Directories);
                ignoreChecks.Add(path);
                if (node?.Stamp != change.After?.Stamp) Conflict(path, "workspace changed");
            }
            catch (Exception ex) when (AtomicFile.IsFileSystemFailure(ex))
            {
                Conflict(path, ex.Message);
            }
        }
        foreach (var path in await view.IgnoredAsync(root, ignoreChecks, ct)) Conflict(path, "now ignored");
        return preview;
    }

    private static void Render(TurnChange change, byte[] before, byte[] after, List<string> lines)
    {
        if (change.Before?.Mode != change.After?.Mode && !OperatingSystem.IsWindows())
            lines.Add($"    mode {Mode(change.Before)} → {Mode(change.After)}");
        if (before.AsSpan().SequenceEqual(after)) return;
        if (!before.Contains((byte)0) && !after.Contains((byte)0))
        {
            try
            {
                var strict = new UTF8Encoding(false, true);
                var diff = UnifiedDiff.Lines(strict.GetString(before), strict.GetString(after));
                if (diff.Count != 0)
                {
                    lines.AddRange(diff);
                    return;
                }
            }
            catch (DecoderFallbackException) { }
        }
        lines.Add($"    Binary or large file ({before.Length} → {after.Length} bytes)");

        static string Mode(TurnImage? image) => image == null ? "absent" : Convert.ToString(image.Mode, 8);
    }
}
