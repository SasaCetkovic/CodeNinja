using CodeNinja.Providers;

namespace CodeNinja.Cli;

// Reset on session switches and exclude sub-agents so First reflects the root session's starting fill.
public sealed class PromptTokenTracker
{
    private readonly Lock _lock = new();
    private long? _first;
    private long? _last;

    public long? Last
    {
        get
        {
            lock (_lock)
            {
                return _last;
            }
        }
    }

    public long? First
    {
        get
        {
            lock (_lock)
            {
                return _first;
            }
        }
    }

    public void Record(ProviderCallRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.InputTokens is long tokens)
        {
            lock (_lock)
            {
                _last = tokens;
                _first ??= tokens;
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _last = null;
            _first = null;
        }
    }
}
