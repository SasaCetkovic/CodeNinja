using System.Text.Json;
using CodeNinja.Session;
using static CodeNinja.Cli.WorkingTreeSnapshots;

namespace CodeNinja.Cli;

internal sealed record TurnManifest(string Session, string Identity, int Number, int Start, int End,
    long Length, string Fingerprint, TurnTree Before, TurnTree After, HashSet<string> Verified);

// A manifest is the commit point. Failed captures and incomplete turns never publish one. No objects are
// shared across sessions, so abandoning a session doesn't require a cross-session garbage collector.
internal sealed partial class TurnArchive(string root, SessionStore source, SensitiveFiles sensitive)
{
    // Pin the physical state directory, not an alias that could redirect the lock, journal or blobs.
    private static string StoreFolder(SessionStore store) => Path.GetDirectoryName(Path.GetFullPath(store.FilePath))!;
    private string SessionFolder { get; } = ProjectTrust.Canonical(StoreFolder(source), root);
    internal string Folder => Path.Combine(SessionFolder, Path.ChangeExtension(Path.GetFileName(source.FilePath), ".undo"));
    private string Recovery => Path.Combine(SessionFolder, "undo-recovery.json");
    private string ObjectPath(string hash) => Path.Combine(Folder, hash + ".blob");
    internal Action<string, string>? Fault { get; init; }

    private void CheckLocation()
    {
        var original = StoreFolder(source);
        if (ProjectTrust.Canonical(root) != root || ProjectTrust.Canonical(original, root) != SessionFolder ||
            ProjectPaths.TryRelative(original, root) != null || ProjectPaths.TryRelative(SessionFolder, root) != null ||
            ProjectPaths.TryRelative(root, SessionFolder) != null || ProjectTrust.Canonical(Folder, root) != Folder)
            throw new IOException("Turn snapshots require private unlinked storage outside the project.");
    }

    private void CheckFolder(bool create)
    {
        CheckLocation();
        if (create)
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Folder);
            else Directory.CreateDirectory(Folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        if (TurnNode.Inspect(Folder) is not { Directory: true } dir || (dir.Mode & 63) != 0)
            throw new IOException("No private turn checkpoints for this session.");
    }

    private static void Publish(string path, byte[] bytes)
    {
        var temp = AtomicFile.TempPathBeside(path);
        try
        {
            AtomicFile.WriteNew(temp, bytes, ownerOnly: true);
            if (!AtomicFile.PublishNew(temp, path)) throw new IOException("Checkpoint publication conflict.");
        }
        finally
        {
            AtomicFile.TryDelete(temp);
        }
    }

    private static byte[] VerifiedBytes(string file, string hash, int limit)
    {
        if (TurnNode.Inspect(file) is not { Regular: true } node || node.Size > limit ||
            !OperatingSystem.IsWindows() && (node.Mode & 63) != 0)
            throw new IOException("Missing or unsafe checkpoint data.");
        var data = File.ReadAllBytes(file);
        if (Digest(data) != hash) throw new IOException("Damaged checkpoint data.");
        return data;
    }

    private byte[] ReadObject(TurnImage? image)
    {
        if (image is null) return [];
        if (image.Hash is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) || !TurnNode.ValidMode(image.Mode))
            throw new IOException("Invalid checkpoint image.");
        return VerifiedBytes(ObjectPath(hash), hash, MaxTurnFile);
    }

    private static string Prefix(ConversationTurn turn) => $"turn-{turn.Number}-{turn.End}-";

    private (TurnManifest Manifest, string Hash) Load(ConversationTurns history, ConversationTurn turn)
    {
        var prefix = Prefix(turn);
        var names = Directory.GetFiles(Folder, prefix + "*.json");
        if (names.Length != 1 || !turn.Complete)
            throw new IOException($"Missing, incomplete or ambiguous checkpoint for turn {turn.Number}.");
        var hash = Path.GetFileNameWithoutExtension(names[0])[prefix.Length..];
        var data = VerifiedBytes(names[0], hash, 64 * 1024 * 1024);
        var manifest = JsonSerializer.Deserialize(data, CliJsonContext.Default.TurnManifest);
        if (manifest == null || manifest.Session != source.SessionId || manifest.Number != turn.Number ||
            manifest.Start != turn.Start || manifest.End != turn.End || manifest.Length < 1 ||
            manifest.Length > history.SourceLength || manifest.Fingerprint != history.Fingerprint(manifest.Length))
            throw new IOException($"Stale checkpoint for turn {turn.Number}.");
        return (manifest, hash);
    }

    private void Save(ConversationTurns history, ConversationTurn turn, TurnWorkspace before, TurnWorkspace after,
        HashSet<string> verified, CancellationToken ct)
    {
        if (before.Identity != after.Identity) throw new IOException("Worktree changed during the turn.");
        CheckFolder(create: true);
        var manifest = new TurnManifest(source.SessionId, before.Identity, turn.Number, turn.Start, turn.End,
            history.SourceLength, history.Fingerprint(history.SourceLength), before.Tree, after.Tree, verified);
        foreach (var change in Revisions(manifest))
        {
            ct.ThrowIfCancellationRequested();
            var path = change.Path;
            if (!change.NetChange || before.Tree.Exclusion(path) != null || after.Tree.Exclusion(path) != null) continue;
            foreach (var checkpoint in new[] { before, after })
            {
                if (!checkpoint.Tree.Files.TryGetValue(path, out var image)) continue;
                var file = ObjectPath(image.Hash);
                if (TurnNode.Inspect(file) == null) Publish(file, checkpoint.Objects[image.Hash]);
                else ReadObject(image);
            }
        }
        var data = JsonSerializer.SerializeToUtf8Bytes(manifest, CliJsonContext.Default.TurnManifest);
        if (data.Length > 64 * 1024 * 1024) throw new IOException("Turn metadata exceeds 64 MiB.");
        Fault?.Invoke("publish", Folder);
        ct.ThrowIfCancellationRequested();
        Publish(Path.Combine(Folder, Prefix(turn) + Digest(data) + ".json"), data);
    }

    private static IEnumerable<TurnChange> Revisions(TurnManifest turn)
    {
        foreach (var path in turn.Before.Files.Keys.Union(turn.After.Files.Keys))
        {
            var before = turn.Before.Files.GetValueOrDefault(path);
            var after = turn.After.Files.GetValueOrDefault(path);
            if (before != after) yield return new TurnChange(path, before, after);
        }
    }

    internal async Task<Capture> BeginAsync(int start, CancellationToken ct)
    {
        CheckLocation();
        Fault?.Invoke("before", root);
        Directory.CreateDirectory(SessionFolder);
        var lease = AcquireLock(liveTurn: true);
        try
        {
            return new Capture(this, start, await CaptureTurnAsync(root, sensitive, ct), lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private string? Stamp(string path) => CheckPath(root, path, sensitive, allowMissingParents: true)?.Stamp;

    // Trees use the directory entry spelling. Never fold distinct names together: both spellings must
    // pass the component checks and name the same revision, not just compare equal after normalization.
    private string EntryName(string full, string path, string stamp)
    {
        var physical = ProjectTrust.Canonical(full);
        if (ProjectPaths.TryRelative(root, physical) is not { Length: > 0 } actual || Path.GetFullPath(actual, root) != physical ||
            actual != path && (Stamp(actual) != stamp ||
                !CheckpointNames.Alias(actual).Equals(CheckpointNames.Alias(path), StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Unverified write target.");
        return actual;
    }

    // The pair of trees shows the interval, not authorship. Grant restore only to a continuous chain of
    // successful built-in file writes that starts and ends at the captured revisions. No parsing shell commands.
    internal sealed class Capture(TurnArchive archive, int start, TurnWorkspace before, FileStream lease) : IDisposable
    {
        private FileStream? _lease = lease;

        // Default plan approval extends this turn. Keep the original tree and observed stamps,
        // but do not exclude restores in other sessions while the operator considers the offer.
        internal void ReleaseLease() => Interlocked.Exchange(ref _lease, null)?.Dispose();
        public void Dispose() => ReleaseLease();

        internal void ReacquireLease()
        {
            archive.CheckLocation();
            _lease ??= archive.AcquireLock(liveTurn: true);
        }

        private readonly Dictionary<string, string?> _last = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ambiguous = new(StringComparer.Ordinal);
        private readonly Lock _lock = new();

        internal Action? Observe(string full)
        {
            if (ProjectPaths.TryRelative(archive.Root, full) is not { Length: > 0 } requested || before.Tree.Exclusion(requested) != null) return null;
            var path = requested;
            try
            {
                var prior = archive.Stamp(requested);
                if (prior != null) path = archive.EntryName(full, requested, prior);
                if (before.Tree.Exclusion(path) != null) return null;
                return () =>
                {
                    lock (_lock)
                    {
                        try
                        {
                            var current = archive.Stamp(requested);
                            if (prior == null && current != null) path = archive.EntryName(full, requested, current);
                            else if (path != requested && archive.Stamp(path) != current) _ambiguous.Add(path);
                            var expected = _last.TryGetValue(path, out var last) ? last : before.Tree.Files.GetValueOrDefault(path)?.Stamp;
                            if (prior != expected || before.Tree.Exclusion(path) != null) _ambiguous.Add(path);
                            _last[path] = current;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _ambiguous.Add(path);
                        }
                    }
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_lock) _ambiguous.Add(path);
                return null;
            }
        }

        internal async Task CompleteAsync(ConversationTurns history, CancellationToken ct)
        {
            if (history.Source != archive.Source || history.Turns.LastOrDefault() is not { Complete: true } turn ||
                turn.Start != start || turn.End != history.UnitCount) return;
            archive.Fault?.Invoke("after", archive.Root);
            var after = await archive.ReadWorkspaceAsync(ct);
            HashSet<string> verified;
            lock (_lock)
            {
                verified = _last.Where(p => !_ambiguous.Contains(p.Key) && p.Value == after.Tree.Files.GetValueOrDefault(p.Key)?.Stamp)
                    .Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            }
            archive.Save(history, turn, before, after, verified, ct);
        }
    }

    private SessionStore Source => source;
    private string Root => root;
    private Task<TurnWorkspace> ReadWorkspaceAsync(CancellationToken ct) => CaptureTurnAsync(root, sensitive, ct);
}
