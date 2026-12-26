using System.Globalization;
using System.Text;
using CodeNinja.Session;

namespace CodeNinja.Cli;

internal sealed class ChatRoom
{
    public const string RecordNote = "Question records are sub-agents' RequestInput questions and how each was settled; " +
                                     "only an answer labelled \"the user's decision\" carries the user's authority.";

    // An idle Claude child can lose its pane without a scheduler state change.
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);

    public ChatRoom(SessionChat chat, int maxWakeRuns, CancellationToken lifetime)
    {
        Chat = chat ?? throw new ArgumentNullException(nameof(chat));
        Scheduler = new ChatScheduler(agent => agent == SessionChat.MainAgent ? chat.HasUnreadMainMention() : chat.HasUnread(agent),
            maxWakeRuns, lifetime, chat.HasPostedAfter);
        chat.MessageAdded += Scheduler.OnMessage;
    }

    public bool ToolHints { get; init; } = true;

    public SessionChat Chat { get; }

    public ChatScheduler Scheduler { get; }

    public event Action<string, string>? WriteFailed;

    public string RosterLine(string viewer)
    {
        return SessionChat.RosterLine(Chat.Members, viewer, State);
    }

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

    public string? TakeDeliveryBlock(string agent)
    {
        // The states are read before the messages are taken: the scheduler's lock is never taken under the chat's.
        var roster = RosterLine(agent);

        return Chat.TakeUnread(agent) is { } delivery ? SessionChat.DeliveryBlock(agent, WithRecordNote(roster, delivery.Messages), delivery, ToolHints) : null;
    }

    /// <summary>A child may have read the operator's mention mid-run without replying, so unread entries alone can miss it.</summary>
    public string? TakeWakeDeliveryBlock(string agent, long? operatorMentionId)
    {
        var roster = RosterLine(agent);
        var delivery = Chat.TakeUnread(agent);
        if (operatorMentionId is not { } opId)
        {
            return delivery is null ? null : SessionChat.DeliveryBlock(agent, WithRecordNote(roster, delivery.Messages), delivery, ToolHints);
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

        return SessionChat.DeliveryBlock(agent, WithRecordNote(roster, messages), new ChatDelivery(messages, delivery?.Remaining ?? 0), ToolHints);
    }

    public static string WithRecordNote(string roster, IReadOnlyList<SessionChatMessage> entries)
    {
        return entries.Any(m => m.IsQuestion) ? roster + "\n" + RecordNote : roster;
    }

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
