using CodeNinja.CodeIntel;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

public class Session
{
    private readonly AppendOnlyList<ExchangeUnit> _exchangeUnits = new();
    private readonly Lock _lock = new();
    private readonly AppendOnlyList<ChatMessage> _transcript = new();
    private bool _repoMapAdopted;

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
        Usage = new UsageLedger(SessionId, store?.FilePath, resume: store?.IsResumed == true, expectUsage: store?.HasLocalHistory == true);
        RepoMap = repoMap ?? RepoMapSnapshot.Empty;
    }

    public string SessionId { get; }
    public Profile CurrentProfile { get; set; }
    public string ProjectRoot { get; }

    /// <summary>Child sessions can reuse the frozen map to avoid scanning and parsing the repository again.</summary>
    public RepoMapSnapshot RepoMap { get; private set; }

    public SessionStore? Store { get; }
    internal UsageLedger Usage { get; init; }
    internal ContextArchive? Archive { get; set; }

    public IReadOnlyList<ChatMessage> Transcript => _transcript.Snapshot;

    public IReadOnlyList<ExchangeUnit> ExchangeUnits => _exchangeUnits.Snapshot;

    /// <summary>Deferred startup needs one chance to replace the placeholder before the map is frozen.</summary>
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

    /// <summary>Restored units are already on disk. Committing them would duplicate them in the session file.</summary>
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

    public void CommitUserMessage(ChatMessage userMessage)
    {
        CommitUnit(new UserExchangeUnit(userMessage));
    }

    public void CommitAssistantExchange(ChatMessage assistantMessage, IReadOnlyList<ChatMessage>? functionResults = null)
    {
        CommitUnit(new AssistantExchangeUnit(assistantMessage, functionResults));
    }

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
