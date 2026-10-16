using System.Collections.ObjectModel;
using CodeNinja.CodeIntel;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
///     Holds the append-only transcript (List&lt;ChatMessage&gt;) and is the only component that writes to it.
///     Commits one exchange unit at a time (AD-2). Readers get an immutable snapshot that a commit swaps for a new one,
///     so a read copies nothing (A11).
/// </summary>
public class Session
{
    private readonly AppendOnlyList<ExchangeUnit> _exchangeUnits = new();
    private readonly Lock _lock = new();
    private readonly AppendOnlyList<ChatMessage> _transcript = new();
    private bool _repoMapAdopted;

    /// <param name="store">Optional session store every committed unit is written through (AD-14).</param>
    public Session(string projectRoot, Profile profile, string? sessionId = null, SessionStore? store = null,
        RepoMapSnapshot? repoMap = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        CurrentProfile = profile ?? throw new ArgumentNullException(nameof(profile));
        ProjectRoot = projectRoot;
        SessionId = sessionId ?? store?.SessionId ?? Guid.CreateVersion7().ToString();
        Store = store;
        RepoMap = repoMap ?? RepoMapSnapshot.Empty;
    }

    public string SessionId { get; }
    public Profile CurrentProfile { get; set; }
    public string ProjectRoot { get; }

    /// <summary>Frozen root map; child sessions can inject this same object without discovering or parsing files.</summary>
    public RepoMapSnapshot RepoMap { get; private set; }

    /// <summary>
    ///     The store committed units are persisted to, if any.
    /// </summary>
    public SessionStore? Store { get; }

    /// <summary>
    ///     Gets a thread-safe, immutable snapshot of all committed messages in the transcript.
    /// </summary>
    public IReadOnlyList<ChatMessage> Transcript => _transcript.Snapshot;

    /// <summary>
    ///     Gets a thread-safe, immutable snapshot of all committed exchange units.
    /// </summary>
    public IReadOnlyList<ExchangeUnit> ExchangeUnits => _exchangeUnits.Snapshot;

    /// <summary>
    ///     Replaces the placeholder map a deferred start gave this session with the one built for it, once; the map is
    ///     frozen from then on, like a map given at construction.
    /// </summary>
    /// <exception cref="InvalidOperationException">The map was already adopted.</exception>
    public void AdoptRepoMap(RepoMapSnapshot repoMap)
    {
        ArgumentNullException.ThrowIfNull(repoMap);
        lock (_lock)
        {
            if (_repoMapAdopted)
            {
                throw new InvalidOperationException("The session's repository map was already adopted.");
            }

            _repoMapAdopted = true;
            RepoMap = repoMap;
        }
    }

    /// <summary>
    ///     Appends a complete exchange unit to the transcript (AD-2) and persists it through the store, if any,
    ///     before the next unit can start.
    /// </summary>
    public void CommitUnit(ExchangeUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        lock (_lock)
        {
            Store?.AppendUnit(unit);
            _exchangeUnits.Append([unit]);
            _transcript.Append(unit.Messages);
        }
    }

    /// <summary>
    ///     Seeds units restored from a session file without persisting them again.
    /// </summary>
    public void Restore(IEnumerable<ExchangeUnit> units)
    {
        ArgumentNullException.ThrowIfNull(units);
        lock (_lock)
        {
            foreach (var unit in units)
            {
                _exchangeUnits.Append([unit]);
                _transcript.Append(unit.Messages);
            }
        }
    }

    /// <summary>
    ///     Commits a single user message exchange unit.
    /// </summary>
    public void CommitUserMessage(ChatMessage userMessage)
    {
        CommitUnit(new UserExchangeUnit(userMessage));
    }

    /// <summary>
    ///     Commits an assistant message and its associated function result messages.
    /// </summary>
    public void CommitAssistantExchange(ChatMessage assistantMessage, IReadOnlyList<ChatMessage>? functionResults = null)
    {
        CommitUnit(new AssistantExchangeUnit(assistantMessage, functionResults));
    }

    /// <summary>
    ///     Produces an isolated snapshot of all committed units for forking (AD-2).
    /// </summary>
    public IReadOnlyList<ChatMessage> ForkSnapshot()
    {
        var transcript = _transcript.Snapshot;
        var snapshot = new List<ChatMessage>(transcript.Count);
        foreach (var msg in transcript)
        {
            var clone = new ChatMessage(msg.Role, msg.Contents.ToList())
            {
                MessageId = msg.MessageId,
                AuthorName = msg.AuthorName,
                CreatedAt = msg.CreatedAt
            };

            if (msg.AdditionalProperties != null)
            {
                clone.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                foreach (var prop in msg.AdditionalProperties)
                {
                    clone.AdditionalProperties[prop.Key] = prop.Value;
                }
            }

            snapshot.Add(clone);
        }

        return snapshot;
    }
}

/// <summary>
///     An append-only list read through snapshots that never change: each append (made under the owner's lock) publishes
///     a read-only view of the items so far. Items go into spare room of the backing array, beyond every earlier view, or
///     into a new array when it is full, so an earlier view never sees a later item.
/// </summary>
internal sealed class AppendOnlyList<T>
{
    private static readonly ReadOnlyCollection<T> _empty = new([]);

    private T[] _items = [];
    private int _count;
    private ReadOnlyCollection<T> _snapshot = _empty;

    public IReadOnlyList<T> Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>Appends <paramref name="items" />; the caller serializes appends.</summary>
    public void Append(IReadOnlyList<T> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        if (_count + items.Count > _items.Length)
        {
            var larger = new T[Math.Max(_count + items.Count, Math.Max(16, _items.Length * 2))];
            Array.Copy(_items, larger, _count);
            _items = larger;
        }

        for (var i = 0; i < items.Count; i++)
        {
            _items[_count + i] = items[i];
        }

        _count += items.Count;
        Volatile.Write(ref _snapshot, new ReadOnlyCollection<T>(new ArraySegment<T>(_items, 0, _count)));
    }
}
