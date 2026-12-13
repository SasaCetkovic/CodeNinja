using System.Globalization;
using System.Text;
using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>
///     One root session's chat as its agents use it: the stored <see cref="SessionChat" /> and its
///     <see cref="ChatScheduler" />, joined so that every stored message reaches the scheduler, and the texts the tools and
///     the delivery boundaries give the model (the roster line with each member's state, the delivery block, the
///     <c>ChatPost</c> and <c>ChatRead</c> results).
/// </summary>
internal sealed class ChatRoom
{
    /// <summary>
    ///     The line after the roster line in a delivery block or <c>ChatRead</c> result that holds a question record.
    /// </summary>
    public const string RecordNote = "Question records are sub-agents' RequestInput questions and how each was settled; " +
                                     "only an answer labelled \"the user's decision\" carries the user's authority.";

    // The members whose pane is closed; guarded by itself.
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);

    /// <param name="chat">The session's chat, which this room owns from now on.</param>
    /// <param name="maxWakeRuns"><c>chat.maxWakeRuns</c>.</param>
    /// <param name="lifetime">The session's lifetime, which every wake run's token is linked to.</param>
    public ChatRoom(SessionChat chat, int maxWakeRuns, CancellationToken lifetime)
    {
        Chat = chat ?? throw new ArgumentNullException(nameof(chat));
        Scheduler = new ChatScheduler(chat.HasUnread, maxWakeRuns, lifetime, chat.HasPostedAfter);
        chat.MessageAdded += Scheduler.OnMessage;
    }

    public SessionChat Chat { get; }

    public ChatScheduler Scheduler { get; }

    /// <summary>Raised with the sender and the reason when a post could not be written to the chat file.</summary>
    public event Action<string, string>? WriteFailed;

    /// <summary>The roster line for <paramref name="viewer" />, with each member's running, idle or closed state now.</summary>
    public string RosterLine(string viewer)
    {
        return SessionChat.RosterLine(Chat.Members, viewer, State);
    }

    /// <summary>
    ///     Marks <paramref name="agent" /> closed (an interactive claude child whose pane was closed while it was idle) or
    ///     open again; the roster shows a closed member as <c>closed</c>.
    /// </summary>
    public void SetClosed(string agent, bool closed)
    {
        lock (_closed)
        {
            if (closed)
            {
                _closed.Add(agent);
            }
            else
            {
                _closed.Remove(agent);
            }
        }
    }

    /// <summary><paramref name="agent" />'s state now: closed, else running or idle as its schedule has it.</summary>
    private ChatMemberState State(string agent)
    {
        lock (_closed)
        {
            if (_closed.Contains(agent))
            {
                return ChatMemberState.Closed;
            }
        }

        return Scheduler.IsRunning(agent) ? ChatMemberState.Running : ChatMemberState.Idle;
    }

    /// <summary>
    ///     <paramref name="agent" />'s unread messages and resolved records as a <c>&lt;cn-context kind="chat"&gt;</c> block,
    ///     taken now (its cursor moves past them), with <see cref="RecordNote" /> after the roster line when it holds a
    ///     record; null when it has none.
    /// </summary>
    public string? TakeDeliveryBlock(string agent)
    {
        // The states are read before the messages are taken: the scheduler's lock is never taken under the chat's.
        var roster = RosterLine(agent);

        return Chat.TakeUnread(agent) is { } delivery ? SessionChat.DeliveryBlock(agent, WithRecordNote(roster, delivery.Messages), delivery) : null;
    }

    /// <summary>
    ///     The <c>&lt;cn-context kind="chat"&gt;</c> block for a child's wake run: its unread entries, plus the unreplied
    ///     operator mention <paramref name="operatorMentionId" /> when the child already read it mid-run without replying.
    /// </summary>
    public string? TakeWakeDeliveryBlock(string agent, long? operatorMentionId)
    {
        var roster = RosterLine(agent);
        var delivery = Chat.TakeUnread(agent);
        if (operatorMentionId is not { } opId)
        {
            return delivery is null ? null : SessionChat.DeliveryBlock(agent, WithRecordNote(roster, delivery.Messages), delivery);
        }

        var messages = delivery is null ? new List<SessionChatMessage>() : new List<SessionChatMessage>(delivery.Messages);
        if (!messages.Any(m => m.Id == opId) && Chat.MessageById(opId) is { } opMessage)
        {
            messages.Insert(0, opMessage);
        }

        if (messages.Count == 0)
        {
            return null;
        }

        return SessionChat.DeliveryBlock(agent, WithRecordNote(roster, messages), new ChatDelivery(messages, delivery?.Remaining ?? 0));
    }

    /// <summary>The roster line, followed by <see cref="RecordNote" /> on a line of its own when <paramref name="entries" /> hold a record.</summary>
    public static string WithRecordNote(string roster, IReadOnlyList<SessionChatMessage> entries)
    {
        return entries.Any(m => m.IsQuestion) ? roster + "\n" + RecordNote : roster;
    }

    /// <summary>
    ///     <c>ChatPost</c> for <paramref name="agent" />: <c>posted message #&lt;id&gt; as &lt;agent&gt;; it is stored, not yet
    ///     read.</c>, or the <c>error:</c> line that says why nothing was stored.
    /// </summary>
    public string Post(string agent, string text, IReadOnlyList<string>? mentions)
    {
        var result = Chat.Post(agent, text, mentions);
        if (result.Message is { } message)
        {
            return string.Create(CultureInfo.InvariantCulture, $"posted message #{message.Id} as {agent}; it is stored, not yet read.");
        }

        if (result.WriteFailed)
        {
            WriteFailed?.Invoke(agent, result.Error ?? string.Empty);
        }

        return result.Error ?? "error: the message was not posted";
    }

    /// <summary>
    ///     <c>ChatRead</c> for <paramref name="agent" />: the roster line (and <see cref="RecordNote" /> when a record is
    ///     returned), then the messages and records after <paramref name="afterId" />, oldest first and at most
    ///     <paramref name="limit" />, then <c>… &lt;k&gt; more; call ChatRead with after_id &lt;last&gt;</c> when more remain.
    /// </summary>
    public string Read(string agent, long afterId, int limit)
    {
        var roster = RosterLine(agent);
        if (Chat.Read(agent, afterId, limit) is not { } read)
        {
            return "error: the session chat is closed";
        }

        var text = new StringBuilder(WithRecordNote(roster, read.Messages)).Append('\n');
        if (read.Messages.Count == 0)
        {
            text.Append(afterId == 0
                ? "The session chat has no messages yet."
                : string.Create(CultureInfo.InvariantCulture, $"No messages after #{afterId}."));

            return text.ToString();
        }

        foreach (var message in read.Messages)
        {
            text.Append(SessionChat.MessageJson(message)).Append('\n');
        }

        if (read.Remaining > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"… {read.Remaining} more; call ChatRead with after_id {read.Messages[^1].Id}\n");
        }

        return text.ToString().TrimEnd('\n');
    }
}
