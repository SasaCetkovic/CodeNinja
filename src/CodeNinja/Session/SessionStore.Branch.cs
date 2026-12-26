using CodeNinja.Tools;

namespace CodeNinja.Session;

public sealed partial class SessionStore
{
    private int _runningTurns;

    internal IDisposable BeginTurn()
    {
        lock (_lock)
        {
            _runningTurns++;
            return new RunningTurn(this);
        }
    }

    private sealed class RunningTurn(SessionStore store) : IDisposable
    {
        public void Dispose()
        {
            lock (store._lock)
            {
                store._runningTurns--;
            }
        }
    }

    internal void AppendTurnInterrupted()
    {
        var buffer = new MemoryStream();
        WriteLine(buffer, "event", w => w.WriteString("kind", "turnInterrupted"));
        Append(buffer);
    }

    // Don't open a second handle, repair a tail, change the append position or create an unused session file.
    internal ConversationTurns ReadTurns(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            CheckIdle();
            if (_stream is null)
            {
                return new ConversationTurns(this, 0, [], new ConversationEvents());
            }

            cancellationToken.ThrowIfCancellationRequested();
            var position = _stream.Position;
            byte[] bytes;
            try
            {
                bytes = ReadSnapshot(_stream);
            }
            finally
            {
                _stream.Position = position;
            }

            var events = new ConversationEvents();
            var reader = new SessionFileReader(FilePath, bytes, validateCopy: true) { Events = events };
            reader.ReadLines(cancellationToken);
            var loaded = reader.ToLoadedSession();
            if (reader.GoodEnd != bytes.Length || !loaded.Header.IsRoot || loaded.Header.SessionId != SessionId ||
                Path.GetFileNameWithoutExtension(FilePath) != SessionId)
            {
                throw new InvalidDataException("Cannot establish complete root session boundaries.");
            }

            return new ConversationTurns(this, bytes.Length, loaded.Units, events);
        }
    }

    private void CheckIdle()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_runningTurns != 0)
        {
            throw new InvalidOperationException("A turn is still in flight.");
        }
    }

    internal OpenedSession PublishBranch(ConversationCut cut, SessionHeader header, string? baseline, AgentMode mode,
        Func<string, bool> trusted, CancellationToken cancellationToken, Action<OpenedSession>? prepare = null)
    {
        lock (_lock)
        {
            CheckIdle();
            if (cut.History.Source != this || _stream?.Length != cut.History.SourceLength)
            {
                throw new InvalidOperationException("The session changed since selection.");
            }

            foreach (var directory in cut.DirectoryDependencies.SelectMany(g => g))
            {
                if (!trusted(directory))
                {
                    throw new InvalidOperationException($"Saved additional directory requires separate trust: {DisplayText.OneLine(directory)}");
                }
            }

            return PublishCopy(Path.GetDirectoryName(FilePath)!, header, baseline, cut.Units, store =>
            {
                var buffer = new MemoryStream();
                WriteLine(buffer, "event", w =>
                {
                    w.WriteString("kind", "fork");
                    w.WriteString("from", SessionId);
                    w.WriteNumber("turn", cut.Turn);
                    w.WriteBoolean("before", cut.Before);
                    w.WriteNumber("units", cut.Units.Count);
                });
                store.Append(buffer);
                store.AppendModeEvent(mode.ToWire());
            }, cancellationToken, (store, index) => CopyBoundary(store, index, cut.DirectoryDependencies, cut.Interrupted), prepare);
        }
    }
}
