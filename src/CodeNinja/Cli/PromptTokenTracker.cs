using CodeNinja.Providers;

namespace CodeNinja.Cli;

/// <summary>
///     The provider-reported prompt tokens (<see cref="ProviderCallRecord.InputTokens" />) of the most recent request that
///     reported them, and of the first one since the start or the last reset. Every session switch resets it, so
///     <see cref="First" /> is the session's starting fill. Only the root session's pipelines record into it, never a
///     sub-agent's. Thread-safe.
/// </summary>
public sealed class PromptTokenTracker
{
    private readonly Lock _lock = new();
    private long? _first;
    private long? _last;

    /// <summary>The last reported prompt tokens; null when no request reported them since the start or the last reset.</summary>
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

    /// <summary>
    ///     The first reported prompt tokens since the start or the last reset, which is the session's starting fill; null
    ///     when no request reported them since then.
    /// </summary>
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

    /// <summary>
    ///     Keeps <paramref name="record" />'s input tokens when it has them, as <see cref="Last" /> and, when it is still
    ///     unset, as <see cref="First" />; a record without them changes nothing.
    /// </summary>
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

    /// <summary>Forgets the last and the first value, as for a resumed or a fresh session.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _last = null;
            _first = null;
        }
    }
}
