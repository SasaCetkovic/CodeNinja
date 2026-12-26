using System.Security.Cryptography;
using System.Text.Json;
using CodeNinja.Session;
using static CodeNinja.Cli.WorkingTreeSnapshots;

namespace CodeNinja.Cli;

internal sealed record TurnRecovery(string Session, string Identity, List<TurnChange> Targets);

internal sealed partial class TurnArchive
{
    // Serialize across sessions in the project store, not through Git's index.lock. A stale lock file
    // is harmless; a stale recovery journal requires manual review before any further restore.
    private FileStream AcquireLock(bool liveTurn = false)
    {
        var file = Path.Combine(SessionFolder, "undo.lock");
        if (TurnNode.Inspect(file) is { Regular: false }) throw new IOException("Unsafe restore lock.");
        var options = new FileStreamOptions
        {
            Access = FileAccess.ReadWrite, Mode = FileMode.OpenOrCreate,
            Share = liveTurn ? FileShare.ReadWrite : FileShare.None
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(file, options);
    }

    internal async Task RestoreAsync(ConversationTurns history, TurnPreview selected, Func<TurnChange, bool> permitted,
        Func<CancellationToken, Task>? branch, CancellationToken ct)
    {
        CheckFolder(create: false);
        using var lease = AcquireLock();
        var current = source.ReadTurns(ct);
        if (current.SourceLength != history.SourceLength || current.Fingerprint(current.SourceLength) != history.Fingerprint(history.SourceLength) ||
            selected.Last != current.Turns.Count || current.Turns[^1].End != current.UnitCount)
            throw new IOException("Session changed or has uncheckpointed work.");
        var plan = await PreviewAsync(current, selected.First, selected.Last, ct, render: false);
        if (selected.Conflicts.Count != 0 || !selected.Hashes.SequenceEqual(plan.Hashes) || selected.Identity != plan.Identity)
            throw new IOException("Stale or conflicting selection.");
        if (plan.Conflicts.Count != 0) throw new IOException("Conflict: " + string.Join(", ", plan.Conflicts.Keys));
        if (!plan.Targets.Any(t => t.NetChange)) throw new IOException("No files to restore.");

        var held = new List<FileStream>();
        try
        {
            // Preflight every target before the first mutation. Keep the actual post-images open until
            // commit, including net-zero targets touched by intermediate turns.
            foreach (var target in plan.Targets)
            {
                ct.ThrowIfCancellationRequested();
                if (!permitted(target)) throw new IOException($"Permission denied: {target.Path}.");
                Expect(plan, target.Path, target.After?.Stamp);
                if (target.After == null) continue;
                var stream = new FileStream(Path.Combine(root, target.Path), FileMode.Open, FileAccess.Read,
                    OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None);
                held.Add(stream);
                if (Convert.ToHexStringLower(SHA256.HashData(stream)) != target.After.Hash)
                    throw new IOException($"Post-image mismatch: {target.Path}.");
            }
            var changes = plan.Targets.Where(t => t.NetChange).ToList();
            var recovery = new TurnRecovery(source.SessionId, plan.Identity, changes);
            var journal = JsonSerializer.SerializeToUtf8Bytes(recovery, CliJsonContext.Default.TurnRecovery);
            Publish(Recovery, journal);
            var applied = new Stack<(TurnChange Target, string? Stamp)>();
            try
            {
                Fault?.Invoke("staged", Recovery);
                // No target is touched until the complete journal and the recovery objects it names are readable.
                CheckFolder(create: false);
                VerifiedBytes(Recovery, Digest(journal), journal.Length);
                foreach (var target in plan.Targets)
                {
                    ct.ThrowIfCancellationRequested();
                    Expect(plan, target.Path, target.After?.Stamp);
                    if (!permitted(target)) throw new IOException($"Permission denied: {target.Path}.");
                    ReadObject(target.Before);
                    ReadObject(target.After);
                }
                // Staging may take time. Rebuild the private view so a checkout or new ignore rule cannot
                // silently change which paths will be touched after confirmation.
                using var view = new PassiveGit();
                if (await TurnIdentityAsync(root, view, ct) != plan.Identity)
                    throw new IOException("The Git worktree changed during restore.");
                var ignored = await view.IgnoredAsync(root, plan.Targets.Select(t => t.Path), ct);
                if (ignored.Count != 0) throw new IOException("Now ignored: " + string.Join(", ", ignored));
                foreach (var target in changes)
                {
                    ct.ThrowIfCancellationRequested();
                    Fault?.Invoke("write", target.Path);
                    if (!permitted(target)) throw new IOException($"Permission denied: {target.Path}.");
                    Apply(plan, target.Path, target.After?.Stamp, target.Before);
                    applied.Push((target, null));
                    var stamp = VerifyWritten(plan, target.Path, target.Before);
                    applied.Pop();
                    applied.Push((target, stamp));
                }
                foreach (var (target, stamp) in applied) Expect(plan, target.Path, stamp);
                ct.ThrowIfCancellationRequested();
                if (branch != null) await branch(ct);
            }
            catch (Exception ex)
            {
                var unresolved = new List<string>();
                foreach (var (target, stamp) in applied)
                {
                    try
                    {
                        Fault?.Invoke("rollback", target.Path);
                        if (stamp == null && target.Before != null) throw new IOException("Unverified write.");
                        Apply(plan, target.Path, stamp, target.After);
                        VerifyWritten(plan, target.Path, target.After);
                    }
                    catch
                    {
                        unresolved.Add(target.Path);
                    }
                }
                if (unresolved.Count != 0)
                    throw new IOException($"Restore failed. Unresolved: {string.Join(", ", unresolved)}. Recovery: {Recovery}", ex);
                File.Delete(Recovery);
                throw;
            }
            // Don't roll back a committed branch on a journal cleanup error.
            File.Delete(Recovery);
        }
        finally
        {
            foreach (var stream in held) stream.Dispose();
        }
    }

    private void Expect(TurnPreview plan, string relative, string? stamp)
    {
        if (CheckPath(root, relative, sensitive, directories: plan.Directories)?.Stamp != stamp)
            throw new IOException($"Conflict: {relative}.");
    }

    private string? VerifyWritten(TurnPreview plan, string relative, TurnImage? image)
    {
        var node = CheckPath(root, relative, sensitive, directories: plan.Directories);
        if (image == null && node == null) return null;
        if (image != null && node is { } file && file.Mode == image.Mode && file.Size <= MaxTurnFile &&
            Digest(File.ReadAllBytes(Path.Combine(root, relative))) == image.Hash)
        {
            Expect(plan, relative, file.Stamp);
            return file.Stamp;
        }
        throw new IOException($"File changed during restore: {relative}.");
    }

    private void Apply(TurnPreview plan, string relative, string? expected, TurnImage? desired)
    {
        Expect(plan, relative, expected);
        var path = Path.Combine(root, relative);
        if (desired == null)
        {
            File.Delete(path);
            return;
        }
        var temp = AtomicFile.TempPathBeside(path);
        try
        {
            AtomicFile.WriteNew(temp, ReadObject(desired), ownerOnly: true);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, (UnixFileMode)desired.Mode);
            Expect(plan, relative, expected);
            File.Move(temp, path, overwrite: expected != null);
        }
        finally
        {
            AtomicFile.TryDelete(temp);
        }
    }
}
