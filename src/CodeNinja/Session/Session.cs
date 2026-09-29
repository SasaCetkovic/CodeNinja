using CodeNinja.Config;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
/// Holds the append-only transcript (List&lt;ChatMessage&gt;) and is the only component that writes to it.
/// Commits one exchange unit at a time (AD-2).
/// </summary>
public class Session
{
    private readonly List<ChatMessage> _transcript = new();
    private readonly List<ExchangeUnit> _exchangeUnits = new();
    private readonly object _lock = new();

    public string SessionId { get; }
    public Profile CurrentProfile { get; set; }
    public string ProjectRoot { get; }

    public Session(string projectRoot, Profile profile, string? sessionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        CurrentProfile = profile ?? throw new ArgumentNullException(nameof(profile));
        ProjectRoot = projectRoot;
        SessionId = sessionId ?? Guid.CreateVersion7().ToString();
    }

    /// <summary>
    /// Gets a thread-safe snapshot of all committed messages in the transcript.
    /// </summary>
    public IReadOnlyList<ChatMessage> Transcript
    {
        get
        {
            lock (_lock)
            {
                return _transcript.ToArray();
            }
        }
    }

    /// <summary>
    /// Gets a thread-safe snapshot of all committed exchange units.
    /// </summary>
    public IReadOnlyList<ExchangeUnit> ExchangeUnits
    {
        get
        {
            lock (_lock)
            {
                return _exchangeUnits.ToArray();
            }
        }
    }

    /// <summary>
    /// Appends a complete exchange unit to the transcript (AD-2).
    /// </summary>
    public void CommitUnit(ExchangeUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        lock (_lock)
        {
            _exchangeUnits.Add(unit);
            _transcript.AddRange(unit.Messages);
        }
    }

    /// <summary>
    /// Commits a single user message exchange unit.
    /// </summary>
    public void CommitUserMessage(ChatMessage userMessage)
    {
        CommitUnit(new UserExchangeUnit(userMessage));
    }

    /// <summary>
    /// Commits an assistant message and its associated function result messages.
    /// </summary>
    public void CommitAssistantExchange(ChatMessage assistantMessage, IReadOnlyList<ChatMessage>? functionResults = null)
    {
        CommitUnit(new AssistantExchangeUnit(assistantMessage, functionResults));
    }

    /// <summary>
    /// Produces an isolated snapshot of all committed units for forking (AD-2).
    /// </summary>
    public IReadOnlyList<ChatMessage> ForkSnapshot()
    {
        lock (_lock)
        {
            var snapshot = new List<ChatMessage>(_transcript.Count);
            foreach (var msg in _transcript)
            {
                var clone = new ChatMessage(msg.Role, msg.Contents.ToList())
                {
                    MessageId = msg.MessageId,
                    AuthorName = msg.AuthorName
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
}
