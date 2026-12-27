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

        // Preflight every target, including net-zero paths, before publishing a journal. Hold only
        // one target open at a time; even delete-sharing handles can prevent Windows replacement.
        foreach (var target in plan.Targets)
        {
            ct.ThrowIfCancellationRequested();
            if (!permitted(target)) throw new IOException($"Permission denied: {target.Path}.");
            VerifyImage(plan, target.Path, target.After, target.After?.Stamp);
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
                VerifyImage(plan, target.Path, target.After, target.After?.Stamp);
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
                Apply(plan, target.Path, target.After, target.After?.Stamp, target.Before);
                applied.Push((target, null));
                var stamp = VerifyImage(plan, target.Path, target.Before);
                applied.Pop();
                applied.Push((target, stamp));
            }
            foreach (var (target, stamp) in applied) VerifyImage(plan, target.Path, target.Before, stamp);
            foreach (var target in plan.Targets.Where(t => !t.NetChange))
                VerifyImage(plan, target.Path, target.After, target.After?.Stamp);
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
                    Apply(plan, target.Path, target.Before, stamp, target.After);
                    VerifyImage(plan, target.Path, target.After);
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

    private void Expect(TurnPreview plan, string relative, string? stamp)
    {
        if (CheckPath(root, relative, sensitive, directories: plan.Directories)?.Stamp != stamp)
            throw new IOException($"Conflict: {relative}.");
    }

    // A replacement gets a new stamp. Check its mode and bytes before accepting that stamp for
    // rollback; when checking an existing image, require the exact stamp as well as the hash.
    private string? VerifyImage(TurnPreview plan, string relative, TurnImage? image, string? stamp = null)
    {
        var node = CheckPath(root, relative, sensitive, directories: plan.Directories);
        if (image == null && node == null) return null;
        if (image == null || node is not { } file || file.Mode != image.Mode || file.Size > MaxTurnFile ||
            stamp != null && stamp != file.Stamp) throw new IOException($"Conflict: {relative}.");
        using (var stream = File.Open(Path.Combine(root, relative), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (Convert.ToHexStringLower(SHA256.HashData(stream)) != image.Hash)
                throw new IOException($"File changed during restore: {relative}.");
        }
        Expect(plan, relative, file.Stamp);
        return file.Stamp;
    }

    private void Apply(TurnPreview plan, string relative, TurnImage? current, string? stamp, TurnImage? desired)
    {
        var path = Path.Combine(root, relative);
        // Check the bytes immediately before either mutation, in both directions. A same-size edit
        // can retain the original timestamp, especially on a coarse-grained filesystem.
        if (desired == null)
        {
            VerifyImage(plan, relative, current, stamp);
            File.Delete(path);
            return;
        }
        Expect(plan, relative, stamp);
        // A valid name can already occupy the entire component limit. Rollback must be able to
        // recreate it without appending a random suffix to that name.
        var temp = AtomicFile.TempPathBeside(Path.Combine(Path.GetDirectoryName(path)!, "undo"));
        try
        {
            AtomicFile.WriteNew(temp, ReadObject(desired), ownerOnly: true);
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(temp, FileAttributes.Archive | (FileAttributes)desired.Mode);
                if (TurnNode.Inspect(temp) is not { Regular: true } file || file.Mode != desired.Mode)
                    throw new IOException($"Cannot restore file attributes: {relative}.");
            }
            else File.SetUnixFileMode(temp, (UnixFileMode)desired.Mode);
            VerifyImage(plan, relative, current, stamp);
            File.Move(temp, path, overwrite: current != null);
        }
        finally
        {
            AtomicFile.TryDelete(temp);
        }
    }
}
