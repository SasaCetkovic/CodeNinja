using System.Reflection;
using System.Text;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// Test-only fault injection for a live <see cref="SessionStore"/>: swaps the store's open file stream for one that
/// throws a chosen exception for writes whose full UTF-8 text matches a predicate, and writes everything else through.
/// The predicate runs once per write, on the whole buffer of one store append (a whole exchange unit, possibly
/// several JSONL lines, or a single event line), so a match fails that entire append.
/// <see cref="FailWritesFromCreation"/> does the same for a store whose file does not exist yet, failing every write.
/// Relies on the store's private <c>_stream</c> and <c>_lock</c> fields; throws if they are missing so a store
/// refactor breaks the helper visibly instead of making the tests vacuous.
/// </summary>
internal static class SessionStoreFaults
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static readonly FieldInfo StreamField = typeof(SessionStore).GetField("_stream", Instance)
        ?? throw new InvalidOperationException("SessionStore._stream not found: SessionStoreFaults needs updating.");

    private static readonly FieldInfo LockField = typeof(SessionStore).GetField("_lock", Instance)
        ?? throw new InvalidOperationException("SessionStore._lock not found: SessionStoreFaults needs updating.");

    /// <summary>
    /// From now on, every write to <paramref name="store"/>'s file whose full text matches <paramref name="matches"/>
    /// throws <paramref name="fault"/>(); other writes reach the file unchanged. <paramref name="matches"/> receives
    /// the full text of each write, i.e. one store append: a whole exchange unit or a single event line.
    /// </summary>
    /// <exception cref="InvalidOperationException">The store has not created its file yet, or its internals changed.</exception>
    public static void FailWrites(SessionStore store, Func<string, bool> matches, Func<Exception> fault)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentNullException.ThrowIfNull(fault);

        if (StreamField.FieldType != typeof(FileStream))
        {
            throw new InvalidOperationException($"SessionStore._stream is {StreamField.FieldType}, expected FileStream: SessionStoreFaults needs updating.");
        }

        object gate = LockField.GetValue(store)
            ?? throw new InvalidOperationException("SessionStore._lock is null: SessionStoreFaults needs updating.");
        lock (gate)
        {
            var current = StreamField.GetValue(store) as FileStream
                ?? throw new InvalidOperationException("SessionStore has no open file yet: install the fault after the file is created.");

            // Release the exclusive lock, then reopen the same file with the same sharing through the faulting stream.
            current.Dispose();
            var faulting = new FaultingFileStream(store.FilePath, matches, fault);
            faulting.Seek(0, SeekOrigin.End);
            StreamField.SetValue(store, faulting);
        }
    }

    /// <summary>
    /// Makes every write of <paramref name="store"/>, which has not created its file yet, fail after the file exists,
    /// as a full disk would: creates the file (empty, with the store's own mode and sharing) through a stream
    /// whose every write throws <paramref name="fault"/>(), and installs it as the store's open file.
    /// </summary>
    /// <exception cref="InvalidOperationException">The store has created its file already, or its internals changed.</exception>
    public static void FailWritesFromCreation(SessionStore store, Func<Exception> fault)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(fault);

        if (StreamField.FieldType != typeof(FileStream))
        {
            throw new InvalidOperationException($"SessionStore._stream is {StreamField.FieldType}, expected FileStream: SessionStoreFaults needs updating.");
        }

        object gate = LockField.GetValue(store)
            ?? throw new InvalidOperationException("SessionStore._lock is null: SessionStoreFaults needs updating.");
        lock (gate)
        {
            if (StreamField.GetValue(store) is not null)
            {
                throw new InvalidOperationException("SessionStore has created its file already: use FailWrites.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
            StreamField.SetValue(store, new FaultingFileStream(store.FilePath, _ => true, fault, FileMode.CreateNew));
        }
    }

    private sealed class FaultingFileStream(string path, Func<string, bool> matches, Func<Exception> fault,
        FileMode mode = FileMode.Open)
        : FileStream(path, mode, FileAccess.ReadWrite, FileShare.None)
    {
        private void Check(ReadOnlySpan<byte> buffer)
        {
            if (matches(Encoding.UTF8.GetString(buffer)))
            {
                throw fault();
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(buffer.AsSpan(offset, count));
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            Check([value]);
            base.WriteByte(value);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Check(buffer.AsSpan(offset, count));
            return base.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Span);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
