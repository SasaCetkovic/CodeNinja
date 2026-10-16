using CodeNinja.CodeIntel;
using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
///     Holds the append-only transcript (List&lt;ChatMessage&gt;) and is the only component that writes to it.
///     Commits one exchange unit at a time. Readers get an immutable snapshot that a commit swaps for a new one,
///     so a read copies nothing.
/// </summary>
public class Session
{
    private readonly AppendOnlyList<ExchangeUnit> _exchangeUnits = new();
    private readonly Lock _lock = new();
    private readonly AppendOnlyList<ChatMessage> _transcript = new();
    private bool _repoMapAdopted;

    /// <param name="store">Optional session store every committed unit is written through.</param>
    public Session(
        string projectRoot,
        Profile profile,
        string? sessionId = null,
        SessionStore? store = null,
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
    ///     Appends a complete exchange unit to the transcript and persists it through the store, if any,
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
    ///     Produces an isolated snapshot of all committed units for forking.
    /// </summary>
    public IReadOnlyList<ChatMessage> ForkSnapshot()
    {
        var transcript = _transcript.Snapshot;
        var snapshot = new List<ChatMessage>(transcript.Count);
        foreach (var message in transcript)
        {
            var clone = new ChatMessage(message.Role, message.Contents.ToList())
            {
                MessageId = message.MessageId,
                AuthorName = message.AuthorName,
                CreatedAt = message.CreatedAt
            };

            if (message.AdditionalProperties != null)
            {
                clone.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                foreach (var property in message.AdditionalProperties)
                {
                    clone.AdditionalProperties[property.Key] = property.Value;
                }
            }

            snapshot.Add(clone);
        }

        return snapshot;
    }
}
