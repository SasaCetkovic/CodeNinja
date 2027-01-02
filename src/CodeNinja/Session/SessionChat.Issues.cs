using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeNinja.Hooks;

namespace CodeNinja.Session;

public sealed record ChatIssueOperation(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("issueId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? IssueId = null,
    [property: JsonPropertyName("assignee"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Assignee = null);

internal sealed record ChatIssueRow(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("reporter")] string Reporter,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("assignee")] string? Assignee,
    [property: JsonPropertyName("assigneeAvailable")] bool? AssigneeAvailable,
    [property: JsonPropertyName("latestUpdateId")] long LatestUpdateId,
    [property: JsonPropertyName("author")] string Author,
    [property: JsonPropertyName("timestamp")] string Timestamp,
    [property: JsonPropertyName("evidence")] string Evidence);

internal sealed record ChatIssuePage(IReadOnlyList<ChatIssueRow> Rows, int Remaining);

internal sealed record ChatIssuePreview(int Count, IReadOnlyList<(long Id, string Status)> Items);

public sealed partial class SessionChat
{
    private const int _IssuePreviewLimit = 5;
    private const int _IssueExcerptLimit = 320;

    internal sealed record IssueState(SessionChatMessage Opening, SessionChatMessage Latest, string Status, string? Assignee);

    // Opening IDs only increase; an unresolved page can jump to an opening ID without traversing history.
    private readonly SortedList<long, IssueState> _issues = [];
    private readonly SortedList<long, IssueState> _unresolvedIssues = [];
    private readonly List<IssueState> _closedIssues = []; // Close ID order, not opening ID order.
    private readonly SortedSet<long> _priorityIssues = [];
    private long _lastIssueUpdateId;
    private long _lastIssueReminderId;

    private static bool HasIssueActor(string actor) => actor == MainAgent ||
        AgentNumber(actor) is var number and > 0 && actor == AgentPrefix + number.ToString(CultureInfo.InvariantCulture);

    // Do not require old children to be active in the new session when replaying their transitions.
    private string? ValidateIssue(string sender, ChatIssueOperation issue, bool replay, out ChatIssueOperation normalized)
    {
        normalized = issue;
        if (!HasIssueActor(sender) || !replay && !_members.Exists(member => member.Id == sender))
        {
            return "error: only main or a chat member can update an issue";
        }

        if (issue.Action == "open")
        {
            return issue.IssueId is null && issue.Assignee is null ? null : "error: opening an issue takes no issue_id or assignee";
        }

        if (issue.Action is not ("assign" or "unassign" or "ready" or "close"))
        {
            return "error: issue_action must be open, assign, unassign, ready or close";
        }

        if (issue.IssueId is not { } id || id <= 0)
        {
            return "error: the issue update requires a positive issue_id";
        }

        if (issue.Action != "assign" && issue.Assignee is not null)
        {
            return "error: assignee is only valid for issue assignment";
        }

        if (!_issues.TryGetValue(id, out var current))
        {
            return string.Create(CultureInfo.InvariantCulture, $"error: the session chat has no issue #{id}");
        }

        if (current.Status == "closed")
        {
            return string.Create(CultureInfo.InvariantCulture, $"error: issue #{id} is closed; open a new issue for a recurrence");
        }

        if (issue.Action == "assign")
        {
            return ValidateIssueAssignment(sender, current, issue, replay, out normalized);
        }

        return issue.Action switch
        {
            "unassign" when sender != MainAgent => "error: only main can unassign an issue",
            "unassign" when current.Status == "open" => "error: only assigned or ready issues can be unassigned",
            "ready" when current.Status != "assigned" || sender != current.Assignee => "error: only the current assignee of an assigned issue can mark it ready",
            "close" when sender != MainAgent => "error: only main can close an issue",
            _ => null
        };
    }

    private string? ValidateIssueAssignment(string sender, IssueState current, ChatIssueOperation issue, bool replay, out ChatIssueOperation normalized)
    {
        normalized = issue;
        if (sender != MainAgent)
        {
            if (current.Status != "open" || issue.Assignee != (replay ? sender : "self"))
            {
                return "error: a sub-agent can only take an unassigned open issue with assignee=self";
            }

            normalized = issue with { Assignee = sender };
            return null;
        }

        return issue.Assignee is { } member && HasIssueActor(member) && (replay || _members.Exists(m => m.Id == member))
            ? null
            : "error: assign the issue to main or a member of this live chat";
    }

    private void ApplyIssue(SessionChatMessage message, ChatIssueOperation issue)
    {
        var id = issue.IssueId ?? message.Id;
        var next = issue.Action == "open"
            ? new IssueState(message, message, "open", null)
            : _issues[id] with { Latest = message };
        next = issue.Action switch
        {
            "assign" => next with { Status = "assigned", Assignee = issue.Assignee },
            "unassign" => next with { Status = "open", Assignee = null },
            "ready" => next with { Status = "ready" },
            "close" => next with { Status = "closed" },
            _ => next
        };

        _issues[id] = next;
        if (next.Status == "closed")
        {
            _unresolvedIssues.Remove(id);
            _closedIssues.Add(next);
        }
        else _unresolvedIssues[id] = next;
        if (next.Status is "open" or "ready") _priorityIssues.Add(id);
        else _priorityIssues.Remove(id);
        _lastIssueUpdateId = message.Id;
    }

    private ChatIssuePreview IssuePreview()
    {
        var ids = _priorityIssues.Take(_IssuePreviewLimit)
            .Concat(_unresolvedIssues.Where(entry => entry.Value.Status == "assigned").Select(entry => entry.Key))
            .Take(_IssuePreviewLimit);
        return new ChatIssuePreview(_unresolvedIssues.Count, ids.Select(id => (id, _unresolvedIssues[id].Status)).ToArray());
    }

    internal ChatIssuePage? ReadIssues(bool all, long afterId, int limit)
    {
        lock (_lock)
        {
            if (_closed) return null;
            var source = all ? _issues : _unresolvedIssues;
            var start = IndexAfterIssue(source.Keys, afterId);
            var count = Math.Min(source.Count - start, Math.Clamp(limit, 1, 200));
            var rows = new ChatIssueRow[count];
            for (var i = 0; i < count; i++) rows[i] = IssueRow(source.Values[start + i]);
            return new ChatIssuePage(rows, source.Count - start - count);
        }
    }

    internal ChatIssueRow? ReadIssue(long id, out bool closed)
    {
        lock (_lock)
        {
            closed = _closed;
            return !closed && _issues.TryGetValue(id, out var issue) ? IssueRow(issue) : null;
        }
    }

    private ChatIssueRow IssueRow(IssueState issue) => new(issue.Opening.Id, issue.Opening.Sender, issue.Opening.Text, issue.Status,
        issue.Assignee, issue.Assignee is { } id ? _members.Exists(member => member.Id == id) : null,
        issue.Latest.Id, issue.Latest.Sender, Timestamp(issue.Latest.Timestamp), issue.Latest.Text);

    private static int IndexAfterIssue(IList<long> keys, long id)
    {
        var low = 0;
        var high = keys.Count;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (keys[middle] <= id) low = middle + 1;
            else high = middle;
        }

        return low;
    }

    internal static string IssueJson(ChatIssueRow row) => JsonSerializer.Serialize(row with
    {
        Description = IssueExcerpt(row.Description, row.Id),
        Evidence = IssueExcerpt(row.Evidence, row.LatestUpdateId)
    }, SessionJsonContext.Relaxed.ChatIssueRow);

    private static string IssueExcerpt(string text, long id)
    {
        if (text.Length > _IssueExcerptLimit)
        {
            var length = char.IsHighSurrogate(text[_IssueExcerptLimit - 1]) ? _IssueExcerptLimit - 1 : _IssueExcerptLimit;
            text = text[..length] + string.Create(CultureInfo.InvariantCulture, $"… [full text in message #{id}]");
        }

        return HookModels.EscapeContextTags(text);
    }

    private static ChatIssueOperation ReadIssueOperation(JsonElement entry)
    {
        var action = entry.GetProperty("action").GetString() ?? throw new FormatException("missing issue action");
        long? id = entry.TryGetProperty("issueId", out var target) ? target.GetInt64() : null;
        var assignee = entry.TryGetProperty("assignee", out var assigneeElement)
            ? assigneeElement.GetString() ?? throw new FormatException("missing issue assignee")
            : null;
        return new ChatIssueOperation(action, id, assignee);
    }
}
