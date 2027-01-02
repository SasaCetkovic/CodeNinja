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
        Scheduler = new ChatScheduler(
            (agent, id) => agent == SessionChat.MainAgent ? chat.HasUnreadMainMention() : chat.UnreadMention(agent, id) is not null,
            maxWakeRuns,
            lifetime,
            chat.HasPostedAfter);
        chat.MessageAdded += Scheduler.OnMessage;
    }

    public bool ToolHints { get; init; } = true;

    public SessionChat Chat { get; }

    public ChatClaims Claims { get; } = new();

    internal MutationRoom? CoordinatedFiles { get; set; }

    internal VerifySession? Verification { get; set; }

    public ChatScheduler Scheduler { get; }

    public event Action<string, string>? WriteFailed;

    private ChatPromptTools DefaultPromptTools => new(ToolHints, ToolHints);

    public string RosterLine(string viewer, bool bounded = false, ChatPromptTools? tools = null)
    {
        var members = Chat.Members;
        if (!bounded) return SessionChat.RosterLine(members, viewer, State);

        const int maxMembers = 12;
        const int maxDescription = 140;
        var visible = members.Take(maxMembers).ToArray();
        if (members.Count > maxMembers && members.FirstOrDefault(member => member.Id == viewer) is { } own && !visible.Contains(own))
        {
            visible[^1] = own;
        }

        for (var i = 0; i < visible.Length; i++)
        {
            if (visible[i].Description is not { Length: > maxDescription } description) continue;
            var length = char.IsHighSurrogate(description[maxDescription - 1]) ? maxDescription - 1 : maxDescription;
            visible[i] = visible[i] with { Description = description[..length] + "…" };
        }

        var roster = SessionChat.RosterLine(visible, viewer, State);
        var hint = (tools ?? DefaultPromptTools).CanRead ? "; see ChatRead for the full roster" : "";
        return members.Count > maxMembers
            ? roster + string.Create(CultureInfo.InvariantCulture, $", … {members.Count - maxMembers} more agents{hint}")
            : roster;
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

    internal ChatMemberState State(string agent)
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

    public string? TakeDeliveryBlock(string agent, bool startOfTurn = false, ChatPromptTools? tools = null)
    {
        // The states are read before the messages are taken: the scheduler's lock is never taken under the chat's.
        var roster = RosterLine(agent);
        return Chat.TakeUnread(agent, startOfTurn) is { } delivery ? RenderDelivery(agent, roster, delivery, tools ?? DefaultPromptTools) : null;
    }

    public string TakeInitialDeliveryBlock(string agent, int earlier)
    {
        // A post after AddMember belongs in the first prompt, not in the count of earlier messages.
        // Use the same bounded roster whether or not a post arrived before this hook.
        var tools = DefaultPromptTools;
        var roster = RosterLine(agent, bounded: true, tools: tools);
        return Chat.TakeUnread(agent) is { } delivery
            ? RenderDelivery(agent, roster + "\n" + SessionChat.JoinSummary(agent, earlier, tools.CanRead), delivery, tools)
            : SessionChat.JoinBlock(agent, roster, earlier, tools);
    }

    private static string RenderDelivery(string agent, string roster, ChatDelivery delivery, ChatPromptTools tools)
    {
        if (delivery.OpenRequestIds.Count > 0)
        {
            roster += "\n" + RequestSummary(delivery.OpenRequestIds, tools);
        }

        if (delivery.Issues is { } issues)
        {
            roster += "\n" + IssueSummary(issues, tools.CanRead);
        }

        return SessionChat.DeliveryBlock(agent, WithRecordNote(roster, delivery.Messages), delivery, tools);
    }

    private static string IssueSummary(ChatIssuePreview issues, bool canRead)
    {
        if (issues.Count == 0) return "No unresolved issues.";

        var items = string.Join(", ", issues.Items.Select(item => string.Create(CultureInfo.InvariantCulture, $"#{item.Id} {item.Status}")));
        var more = issues.Count > issues.Items.Count ? ", …" : "";
        var hint = canRead ? " List with ChatRead issues=open." : "";
        return string.Create(CultureInfo.InvariantCulture, $"Unresolved issues ({issues.Count}): {items}{more}.{hint}");
    }

    private static string RequestSummary(IReadOnlyList<long> open, ChatPromptTools tools)
    {
        var ids = string.Join(", ", open.Take(ChatDelivery.RequestPreviewLimit).Select(id => "#" + id.ToString(CultureInfo.InvariantCulture)));
        var hint = (tools.CanRead, tools.CanPost) switch
        {
            (true, true) => " List with ChatRead requests_only=true; close with ChatPost resolves=<id> and the outcome.",
            (true, false) => " List with ChatRead requests_only=true.",
            (false, true) => " Close with ChatPost resolves=<id> and the outcome.",
            _ => ""
        };
        return "Open requests for main: " + ids + (open.Count > ChatDelivery.RequestPreviewLimit ? ", …" : "") + "." + hint;
    }

    /// <summary>A child may have read the operator's mention mid-run without replying, so unread entries alone can miss it.</summary>
    public string? TakeWakeDeliveryBlock(string agent, long? operatorMentionId, ChatPromptTools? tools = null)
    {
        var roster = RosterLine(agent);
        var delivery = Chat.TakeUnread(agent);
        var promptTools = tools ?? DefaultPromptTools;
        // A typed turn can answer the operator while a scheduled wake waits for the pane.
        if (operatorMentionId is not { } opId || Chat.HasPostedAfter(agent, opId))
        {
            return delivery is null ? null : SessionChat.DeliveryBlock(agent, WithRecordNote(roster, delivery.Messages), delivery, promptTools);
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

        return SessionChat.DeliveryBlock(agent, WithRecordNote(roster, messages), new ChatDelivery(messages, delivery?.Remaining ?? 0), promptTools);
    }

    public static string WithRecordNote(string roster, IReadOnlyList<SessionChatMessage> entries)
    {
        return entries.Any(m => m.IsQuestion) ? roster + "\n" + RecordNote : roster;
    }

    public string Post(
        string agent,
        string text,
        IReadOnlyList<string>? mentions,
        bool request = false,
        long? resolves = null,
        string? integration = null,
        ChatIssueOperation? issue = null)
    {
        var result = Chat.Post(agent, text, mentions, request: request, resolves: resolves, integration: integration, issue: issue);
        if (result.Message is { } message)
        {
            var receipt = string.Create(CultureInfo.InvariantCulture, $"posted message #{message.Id} as {agent}; it is stored, not yet read.");
            if (message.Issue is { } operation)
            {
                receipt += string.Create(CultureInfo.InvariantCulture, $" Stored issue #{operation.IssueId ?? message.Id} {operation.Action}.");
            }

            return result.OutstandingIssues is { } issues ? receipt + "\nWarning: " + IssueSummary(issues, ToolHints) : receipt;
        }

        if (result.WriteFailed)
        {
            WriteFailed?.Invoke(agent, result.Error ?? string.Empty);
        }

        return result.Error ?? "error: the message was not posted";
    }

    public string ReadIssue(long id)
    {
        if (id <= 0) return "error: issue_id must be a positive 64-bit integer";
        if (Chat.ReadIssue(id, out var closed) is { } issue) return SessionChat.IssueJson(issue);
        return closed ? "error: the session chat is closed" : string.Create(CultureInfo.InvariantCulture, $"error: the session chat has no issue #{id}");
    }

    public string ReadIssues(bool all, long afterId, int limit, bool interactive = false)
    {
        if (Chat.ReadIssues(all, afterId, limit) is not { } page) return "error: the session chat is closed";
        if (page.Rows.Count == 0) return all ? "No issues on this page." : "No unresolved issues on this page.";

        var text = new StringBuilder();
        foreach (var issue in page.Rows)
        {
            text.Append(SessionChat.IssueJson(issue)).Append('\n');
        }

        if (page.Remaining > 0)
        {
            var filter = all ? "all" : "open";
            var last = page.Rows[^1].Id;
            text.Append(CultureInfo.InvariantCulture, $"… {page.Remaining} more issues; continue with ");
            if (interactive) text.Append(CultureInfo.InvariantCulture, $"codeninja-chat read --issues {filter} --after {last}");
            else text.Append(CultureInfo.InvariantCulture, $"ChatRead issues={filter} after_id={last}");
        }

        return text.ToString().TrimEnd('\n');
    }

    public string Read(string agent, long afterId, int limit, bool requestsOnly = false, int? claimsOffset = null)
    {
        // A claims page is independent of message delivery. Don't touch the agent's unread cursor.
        if (claimsOffset is { } offset)
        {
            if (requestsOnly)
            {
                return "error: claims_offset cannot be combined with requests_only=true";
            }

            if (offset < 0)
            {
                return "error: claims_offset must be a non-negative integer";
            }

            return Chat.IsClosed ? "error: the session chat is closed" : Claims.Summary(offset, limit);
        }

        var roster = RosterLine(agent);
        if (Chat.Read(agent, afterId, limit, requestsOnly) is not { } read)
        {
            return "error: the session chat is closed";
        }

        var text = new StringBuilder(WithRecordNote(roster, read.Messages)).Append('\n');
        if (afterId == 0 && Claims.Summary() is { Length: > 0 } claims)
        {
            text.Append(claims).Append('\n');
        }

        if (read.OpenRequestIds.Count > 0)
        {
            text.Append(RequestSummary(read.OpenRequestIds, DefaultPromptTools)).Append('\n');
        }

        if (read.Messages.Count == 0)
        {
            if (requestsOnly)
            {
                return text.Append("No open requests on this page.").ToString();
            }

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
            text.Append(CultureInfo.InvariantCulture, $"… {read.Remaining} more; call ChatRead with after_id {read.Messages[^1].Id}");
            if (requestsOnly) text.Append(" and requests_only=true");
        }

        return text.ToString().TrimEnd('\n');
    }
}
