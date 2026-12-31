using CodeNinja.Tools;

namespace CodeNinja.Cli;

// Only in-process native calls participate. Sessions on the same checkout share exclusion and
// revisions, but never agent names, advisory claims, observations or verification attribution.
internal sealed class MutationRoom : IDisposable
{
    private const int _MaxVersions = 16384;
    private const int _MaxReceipts = 4096;
    private static readonly Dictionary<string, Workspace> _workspaces = new(StringComparer.Ordinal);

    private readonly Guid _epoch = Guid.NewGuid();
    private readonly string _root;
    private readonly Workspace _workspace;
    private readonly Func<string, string?>? _claimOwner;
    private bool _closed;

    private sealed record Owner(Guid Epoch, string Agent, Guid Run, string? CallId);
    private sealed record Receipt(Owner Owner, string Operation, string Relative, long Sequence, string? Stamp, string? Digest);
    private readonly record struct Revision(long Sequence, long LastAttempt);

    // All table access is under _workspaces. Never inspect a file or call chat under this lock.
    private sealed class Workspace
    {
        public int Rooms;
        public int Active;
        public long Generation;
        public long Floor;
        public bool Restoring;
        public readonly Dictionary<string, Owner> Busy = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<Owner>> Traversing = new(StringComparer.OrdinalIgnoreCase);
        // Missing paths have no physical spelling or node ID. Even Linux can host case-insensitive mounts.
        public readonly Dictionary<string, Revision> Versions = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, Receipt> Receipts = new(StringComparer.Ordinal);
        public bool UntrackedReads;

        public Revision Version(string key) => Versions.GetValueOrDefault(key, new Revision(Floor, Floor));
    }

    private MutationRoom(string root, Workspace workspace, Func<string, string?>? claimOwner)
    {
        _root = root;
        _workspace = workspace;
        _claimOwner = claimOwner;
    }

    internal static MutationRoom Open(string projectRoot, Func<string, string?>? claimOwner = null)
    {
        var root = MutationTarget.CanonicalRoot(projectRoot);
        lock (_workspaces)
        {
            if (!_workspaces.TryGetValue(root, out var workspace)) _workspaces.Add(root, workspace = new());
            workspace.Rooms++;
            return new MutationRoom(root, workspace, claimOwner);
        }
    }

    internal IMutationObserver Bind(string agentId) => new Binding(this, agentId);

    internal (long Generation, int Active) State
    {
        get { lock (_workspaces) return (_workspace.Generation, _workspace.Active); }
    }

    internal string? MatchingWriter(string path, string sha256)
    {
        var generation = State.Generation;
        var target = MutationTarget.Inspect(_root, Path.GetFullPath(path, _root), delete: false);
        if (target.Node is not { Regular: true } node || target.Relative == null) return null;
        lock (_workspaces)
        {
            return !_closed && generation == _workspace.Generation && !_workspace.Restoring && !target.ObservedKeys().Any(_workspace.Busy.ContainsKey) &&
                   _workspace.Receipts.TryGetValue(target.PathName, out var receipt) && receipt.Owner.Epoch == _epoch &&
                   target.VersionKeys().All(key => receipt.Sequence == _workspace.Version(key).Sequence) && receipt.Stamp == node.Stamp &&
                   string.Equals(receipt.Digest, sha256, StringComparison.OrdinalIgnoreCase)
                ? receipt.Owner.Agent : null;
        }
    }

    internal async Task<IDisposable?> TryRestoreAsync(CancellationToken cancellationToken)
    {
        // Never queue indefinitely behind a native call abandoned by WaitAsync.
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_workspaces)
            {
                if (_closed) return null;
                if (_workspace.Active == 0)
                {
                    _workspace.Generation++;
                    _workspace.Active++;
                    _workspace.Restoring = true;
                    return new RestoreBarrier(this);
                }
            }
            if (attempt == 10) return null;
            await Task.Delay(25, cancellationToken);
        }
    }

    private sealed class RestoreBarrier(MutationRoom room) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (_workspaces)
            {
                if (_disposed) return;
                _disposed = true;
                var workspace = room._workspace;
                workspace.Restoring = false;
                workspace.Active--;
                workspace.Receipts.Clear();
                // Restore can replace files or fail during rollback. Require fresh reads of known paths.
                var seq = ++workspace.Generation;
                foreach (var key in workspace.Versions.Keys) workspace.Versions[key] = new(seq, seq);
                if (workspace.Floor != 0 || workspace.UntrackedReads) workspace.Floor = seq;
                workspace.UntrackedReads = false;
                room.RemoveIfUnused();
            }
        }
    }

    public void Dispose()
    {
        lock (_workspaces)
        {
            if (_closed) return;
            _closed = true;
            _workspace.Rooms--;
            foreach (var (key, receipt) in _workspace.Receipts)
            {
                if (receipt.Owner.Epoch == _epoch) _workspace.Receipts.Remove(key);
            }
            RemoveIfUnused();
        }
    }

    private void RemoveIfUnused()
    {
        if (_workspace.Rooms == 0 && _workspace.Active == 0) _workspaces.Remove(_root);
    }

    private string? ClaimWarning(string? relative, string agent)
    {
        if (_claimOwner == null || string.IsNullOrEmpty(relative) || relative.Contains('\\')) return null;
        try
        {
            return _claimOwner(relative) is { Length: > 0 and <= 64 } owner && owner != agent
                ? $"Advisory: {DisplayText.OneLine(owner)} has claimed this file. Coordinate further changes with them." : null;
        }
        catch
        {
            // Advisory intent is neither a permission nor a veto.
            return null;
        }
    }

    private sealed class Binding(MutationRoom room, string agent) : IMutationObserver
    {
        private readonly Guid _run = Guid.NewGuid();
        private readonly Dictionary<string, long> _seen = new(StringComparer.OrdinalIgnoreCase);
        private Workspace Table => room._workspace;

        public string? TryBegin(string path, string operation, string? callId, out NativeFileCall? call)
        {
            call = null;
            // Neither metadata nor chat can run under the table lock. A peer can replace a link
            // in that gap, so never reserve (or acknowledge a read) using a stale set of names.
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var generation = room.State.Generation;
                var target = MutationTarget.Inspect(room._root, path, operation == DeleteTool.Name);
                var warning = operation == ReadTool.Name ? null : room.ClaimWarning(target.Relative, agent);
                lock (_workspaces)
                {
                    if (room._closed) return "error: the session is closed";
                    if (generation != Table.Generation) continue;
                    if (operation == ReadTool.Name)
                    {
                        call = WatchRead(target);
                        return null;
                    }
                    if (Table.Restoring) return "error: a restore is in progress. Read the file again after the restore.";
                    if (Conflict(target, operation) is { } error) return error;
                    var owner = new Owner(room._epoch, agent, _run, callId);
                    Reserve(target, owner);
                    call = new NativeFileCall
                    {
                        Warning = warning,
                        FinishMutation = file => Finish(new Mutation(owner, operation, path, target), file)
                    };
                    return null;
                }
            }
            return "error: workspace changed during file inspection. Read the file again before retrying.";
        }

        private string? Conflict(MutationTarget target, string operation)
        {
            foreach (var key in target.ObservedKeys())
            {
                if (Table.Busy.TryGetValue(key, out var busy)) return Busy(busy);
            }
            foreach (var key in target.Keys)
            {
                if (Table.Traversing.TryGetValue(key, out var users)) return Busy(users[0]);
            }
            if (operation != EditTool.Name && target.ObservedKeys().Any(key => _seen.GetValueOrDefault(key) < Table.Version(key).Sequence))
            {
                return "error: this file changed or was deleted. Read the whole file again in a separate round before Write or Delete, or use Edit for an exact match.";
            }
            return null;

            string Busy(Owner busy)
            {
                var whose = busy.Epoch == room._epoch ? busy.Agent : "another session";
                return $"error: this file is being edited by {whose}. Read it again after the edit; coordinate further changes with {whose}.";
            }
        }

        private void Reserve(MutationTarget target, Owner owner)
        {
            var seq = ++Table.Generation;
            Table.Active++;
            foreach (var key in target.Keys) Table.Busy.Add(key, owner);
            // Many disjoint writes can traverse the same directory link. Only unlinking it conflicts.
            foreach (var key in target.Traversal)
            {
                if (!Table.Traversing.TryGetValue(key, out var users)) Table.Traversing[key] = users = [];
                users.Add(owner);
            }
            foreach (var key in target.VersionKeys()) Table.Versions[key] = Table.Version(key) with { LastAttempt = seq };
        }

        private NativeFileCall? WatchRead(MutationTarget target)
        {
            // After restart, undo can replace a file with no native mutation history. Track read
            // names (including missing ones) before dispatch, so restore invalidates pending reads
            // too, without imposing a blanket reread of unrelated new paths.
            foreach (var key in target.Keys)
            {
                if (Table.Versions.Count < _MaxVersions) Table.Versions.TryAdd(key, Table.Version(key));
                else if (!Table.Versions.ContainsKey(key)) Table.UntrackedReads = true;
            }
            if (Table.Restoring || target.ObservedKeys().Any(Table.Busy.ContainsKey)) return null;
            var start = Table.Generation;
            return new NativeFileCall
            {
                CommitRead = missing =>
                {
                    // A missing-file result is a baseline only for a metadata-confirmed absence.
                    if (missing && (!target.Resolved || target.Node != null)) return;
                    lock (_workspaces)
                    {
                        if (room._closed || Table.Restoring || target.ObservedKeys().Any(Table.Busy.ContainsKey) ||
                            target.ObservedKeys().Any(key => Table.Version(key).LastAttempt > start)) return;
                        foreach (var key in target.ObservedKeys()) Remember(key, Table.Version(key).Sequence);
                    }
                }
            };
        }

        private void Remember(string key, long sequence)
        {
            if (sequence == 0) return;
            if (_seen.Count >= _MaxVersions) _seen.Clear();
            _seen[key] = sequence;
        }

        private sealed record Mutation(Owner Owner, string Operation, string Path, MutationTarget Before);

        private void Finish(Mutation mutation, NativeFileCall file)
        {
            var after = file.Attempted ? MutationTarget.Inspect(room._root, mutation.Path, mutation.Operation == DeleteTool.Name) : null;
            lock (_workspaces)
            {
                var seq = ++Table.Generation;
                if (Table.Versions.Count > _MaxVersions)
                {
                    // Never forget that a peer revision once existed when discarding old tombstones.
                    Table.Floor = seq;
                    Table.Versions.Clear();
                    Table.Receipts.Clear();
                }
                if (after != null) Record(mutation, after, file, seq);
                foreach (var key in mutation.Before.Keys) Table.Busy.Remove(key);
                foreach (var key in mutation.Before.Traversal)
                {
                    var users = Table.Traversing[key];
                    users.Remove(mutation.Owner);
                    if (users.Count == 0) Table.Traversing.Remove(key);
                }
                Table.Active--;
                room.RemoveIfUnused();
            }
        }

        private void Record(Mutation mutation, MutationTarget after, NativeFileCall file, long seq)
        {
            var before = mutation.Before;
            var success = file.Deleted || file.Digest != null;
            // A failed physical write can have truncated the file. Invalidate provenance and
            // require even this invoker to reread. Unmatched Edits never reach this branch.
            Table.Receipts.Remove(before.PathName);
            Table.Receipts.Remove(after.PathName);
            foreach (var key in before.VersionKeys().Concat(after.VersionKeys()))
            {
                Table.Versions[key] = new(seq, seq);
                if (success) Remember(key, seq);
            }
            if (room._closed || !success || before.Relative == null || before.Relative != after.Relative ||
                (file.Deleted ? after.Node != null : after.Node is not { Regular: true }) ||
                !file.Deleted && before.Node is { } existing && existing.Id != after.Node?.Id) return;

            if (Table.Receipts.Count >= _MaxReceipts) Table.Receipts.Remove(Table.Receipts.Keys.First());
            Table.Receipts[after.PathName] = new(mutation.Owner, mutation.Operation, before.Relative, seq, after.Node?.Stamp, file.Digest);
        }
    }
}
