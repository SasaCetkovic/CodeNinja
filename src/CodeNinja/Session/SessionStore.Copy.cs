namespace CodeNinja.Session;

internal sealed record RecoveryPreview(LoadedSession Prefix, ConversationEvents Events, int? CorruptLine, int FirstOmittedLine, int LastLine, int OmittedBytes);

public sealed partial class SessionStore
{
    /// <summary>Inspect the locked source without applying Open's in-place tail repair.</summary>
    internal static RecoveryPreview PreviewRecovery(FileStream source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = ReadSnapshot(source);
        var events = new ConversationEvents();
        var reader = new SessionFileReader(source.Name, bytes, validateCopy: true) { Events = events };
        int? corruptLine = null;
        try
        {
            reader.ReadLines(cancellationToken);
        }
        catch (SessionCorruptException ex)
        {
            // GoodEnd still points before the entire incomplete exchange, not just the bad result.
            corruptLine = ex.LineNumber;
        }

        if (reader.GoodEnd == 0)
        {
            throw new InvalidDataException("No valid session header.");
        }

        if (reader.GoodEnd == bytes.Length)
        {
            throw new InvalidDataException("Session is intact. Use --resume instead.");
        }

        var prefix = reader.ToLoadedSession();
        if (string.IsNullOrWhiteSpace(prefix.Header.Profile))
        {
            throw new InvalidDataException("Missing profile name in session header.");
        }

        if (prefix.Units.FirstOrDefault() is not UserExchangeUnit || !prefix.Units.Any(u => u is AssistantExchangeUnit))
        {
            throw new InvalidDataException("No complete exchange before the damage.");
        }

        var end = (int)reader.GoodEnd;
        var keptLines = bytes.AsSpan(0, end).Count((byte)'\n');
        var lastLine = keptLines + bytes.AsSpan(end).Count((byte)'\n') + (bytes[^1] == '\n' ? 0 : 1);
        return new RecoveryPreview(prefix, events, corruptLine, keptLines + 1, lastLine, bytes.Length - end);
    }

    internal static string PublishRecovery(string folder, string project, RecoveryPreview preview, CancellationToken cancellationToken)
    {
        var prefix = preview.Prefix;
        var header = new SessionHeader(Guid.CreateVersion7().ToString(), project, prefix.ProfileName, prefix.Prefix);
        var dirs = preview.Events.Directories.ToLookup(d => d.Value, d => d.Key);
        var copy = PublishCopy(folder, header, null, prefix.Units,
            store => store.AppendModeEvent("ask"), cancellationToken,
            (store, index) => CopyBoundary(store, index, dirs, preview.Events.Interrupted));
        copy.Store.Dispose();
        return header.SessionId;
    }

    private static void CopyBoundary(SessionStore store, int index, ILookup<int, string> dirs, IReadOnlySet<int> interrupted)
    {
        if (interrupted.Contains(index))
        {
            store.AppendTurnInterrupted();
        }

        if (dirs.Contains(index))
        {
            // Preserve the original point at which a grant became necessary, never the active scope.
            // Older readers understand the pair and also see an empty list when the file is published.
            store.AppendDirsEvent(dirs[index].ToArray());
            store.AppendDirsEvent([]);
        }
    }

    /// <summary>
    ///     Publish a new, independent conversation. Re-read the exact bytes under the staging file's lock;
    ///     never repair an incomplete copy or release the lock between validation, publication and adoption.
    /// </summary>
    internal static OpenedSession PublishCopy(
        string folder,
        SessionHeader header,
        string? baselineTree,
        IReadOnlyList<ExchangeUnit> units,
        Action<SessionStore>? appendEvents,
        CancellationToken cancellationToken,
        Action<SessionStore, int>? atBoundary = null,
        Action<OpenedSession>? prepare = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!header.IsRoot || string.IsNullOrWhiteSpace(header.Profile))
        {
            throw new ArgumentException("A conversation copy requires a root id and profile.");
        }

        var target = PathFor(folder, header.SessionId);
        var temp = AtomicFile.TempPathBeside(target);
        using var staging = new SessionStore(temp, header.SessionId, () => header, null, null);
        staging.SetBaselineTree(baselineTree);
        var stream = staging._stream = staging.CreateFile(forPublication: true);
        try
        {
            appendEvents?.Invoke(staging);
            atBoundary?.Invoke(staging, 0);
            for (var index = 0; index < units.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                staging.AppendUnit(units[index]);
                atBoundary?.Invoke(staging, index + 1);
            }

            // The copied prompts describe the old scope. Announce the new one on the first new prompt.
            var marker = new MemoryStream();
            WriteLine(marker, "event", w => w.WriteString("kind", "copy"));
            staging.Append(marker);
            stream.Flush(flushToDisk: true);
            var reader = new SessionFileReader(target, ReadSnapshot(stream), validateCopy: true);
            reader.ReadLines(cancellationToken);
            var loaded = reader.ToLoadedSession();
            if (reader.GoodEnd != stream.Length || loaded.Units.Count != units.Count ||
                loaded.Goal != null || loaded.AdditionalDirectories is { Count: > 0 })
            {
                throw new InvalidDataException("Incomplete conversation or active permissions in copy.");
            }

            var opened = BindLoaded(stream, loaded, resumed: false);
            // Prepare replay and bind the provider while the new ID is still invisible to --resume.
            cancellationToken.ThrowIfCancellationRequested();
            prepare?.Invoke(opened);
            cancellationToken.ThrowIfCancellationRequested();
            if (!AtomicFile.PublishNew(temp, target))
            {
                throw new IOException("A session already exists at the destination.");
            }

            staging._stream = null; // opened.Store now owns the lock.
            return opened;
        }
        finally
        {
            AtomicFile.TryDelete(temp);
        }
    }
}
