namespace CodeNinja.Config;

/// <summary>
///     Thread-safe in-memory buffer for <see cref="IHookDiagnostics" /> events.
///     Used during early CLI configuration loading before a session (and its session ID) exists.
/// </summary>
public sealed class BufferedHookDiagnostics : IHookDiagnostics
{
    private readonly List<Entry> _entries = new();
    private readonly Lock _lock = new();

    /// <summary>
    ///     Records a diagnostic event into the buffer.
    /// </summary>
    public void Write(string kind, object fields)
    {
        lock (_lock)
        {
            _entries.Add(new Entry(kind, fields));
        }
    }

    /// <summary>
    ///     Drains all buffered events into the target sink and clears the buffer.
    ///     Thread-safe and idempotent if called multiple times or when empty.
    /// </summary>
    public void DrainTo(IHookDiagnostics target)
    {
        ArgumentNullException.ThrowIfNull(target);

        List<Entry> toDrain;
        lock (_lock)
        {
            if (_entries.Count == 0)
            {
                return;
            }

            toDrain = new List<Entry>(_entries);
            _entries.Clear();
        }

        foreach (var (kind, fields) in toDrain)
        {
            target.Write(kind, fields);
        }
    }

    private readonly record struct Entry(string Kind, object Fields);
}