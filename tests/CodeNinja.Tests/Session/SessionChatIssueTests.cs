using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Session;

namespace CodeNinja.Tests.Session;

public sealed class SessionChatIssueTests : IDisposable
{
    private const string _LegacyHeader = """{"t":"header","schema":"codeninja.chat","version":1,"sessionId":"root"}""";
    private readonly string _root = Directory.CreateTempSubdirectory("cn-issues-").FullName;
    private readonly SessionChatLimits _limits = new(4000, 0, 20);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void InvalidOperationsConsumeNoIdAndNotifyNobody()
    {
        using var chat = NewChat();
        var notifications = new List<long>();
        chat.MessageAdded += message => notifications.Add(message.Id);
        Reject(chat, "operator", "open");
        Reject(chat, "verify", "open");
        Reject(chat, "agent-99", "open");
        Reject(chat, "agent-1", "unknown");
        Reject(chat, "agent-1", "open", 1);
        Reject(chat, "agent-1", "open", assignee: "self");
        Assert.Null(chat.Post("main", " ", null, issue: new("open")).Message);
        Assert.Null(chat.Post("main", "finding", ["agent-99"], issue: new("open")).Message);
        Assert.Null(chat.Post("main", "finding", null, integration: "passed", issue: new("open")).Message);
        Assert.Null(chat.Post("agent-1", "finding", null, request: true, issue: new("open")).Message);
        Assert.Empty(notifications);
        Assert.False(File.Exists(chat.FilePath));

        Assert.Equal(1, Commit(chat, "agent-1", "open").Id);
        Reject(chat, "agent-1", "assign", assignee: "self");
        Reject(chat, "agent-1", "assign", 0, "self");
        Reject(chat, "agent-1", "assign", -1, "self");
        Reject(chat, "agent-1", "assign", 2, "self");
        Reject(chat, "agent-1", "assign", 1);
        Reject(chat, "agent-1", "assign", 1, "agent-1");
        Reject(chat, "agent-1", "assign", 1, "agent-2");
        Reject(chat, "main", "assign", 1, "self");
        Reject(chat, "main", "assign", 1, "agent-99");
        Reject(chat, "main", "assign", 1, "operator");
        Reject(chat, "main", "unassign", 1);
        Reject(chat, "agent-1", "ready", 1);
        Reject(chat, "main", "ready", 1);
        Reject(chat, "agent-1", "close", 1);
        Reject(chat, "main", "close", 1, "main");
        Assert.Equal([1L], notifications);

        var assignment = Commit(chat, "agent-1", "assign", 1, "self");
        Assert.Equal("agent-1", assignment.Issue!.Assignee);
        Assert.Empty(assignment.Mentions);
        Reject(chat, "agent-1", "unassign", 1);
        Reject(chat, "agent-1", "assign", 1, "self");
        Reject(chat, "agent-2", "assign", 1, "self");
        Reject(chat, "agent-2", "ready", 1);
        Reject(chat, "main", "ready", 1);
        Reject(chat, "agent-1", "ready", 1, "agent-1");

        Commit(chat, "agent-1", "ready", 1);
        Reject(chat, "agent-1", "ready", 1);
        Reject(chat, "agent-2", "assign", 1, "self");
        Commit(chat, "main", "assign", 1, "main");
        Reject(chat, "agent-1", "ready", 1);
        Commit(chat, "main", "ready", 1);
        Commit(chat, "main", "close", 1);
        Reject(chat, "main", "assign", 1, "main");
        Reject(chat, "main", "unassign", 1);
        Reject(chat, "main", "ready", 1);
        Reject(chat, "main", "close", 1);
        Assert.Equal([1L, 2L, 3L, 4L, 5L, 6L], notifications);
        Assert.Empty(chat.ReadIssues(false, 0, 50)!.Rows);
        Assert.Equal("closed", chat.ReadIssue(1, out _)!.Status);
    }

    [Fact]
    public void ReviewSeparatesOpeningOrderFromCloseOrderAndNeverAcknowledgesMessages()
    {
        using var chat = NewChat();
        for (var i = 0; i < 5; i++) Commit(chat, "agent-1", "open");
        Commit(chat, "main", "assign", 1, "agent-1");
        Commit(chat, "main", "close", 3, text: "fixed");
        Commit(chat, "main", "close", 2, text: "accepted risk");
        Commit(chat, "main", "close", 5, text: "duplicate of #4");
        var review = chat.ReadReview();
        Assert.Equal([1L, 4L], review.Issues.Rows.Select(row => row.Issue.Opening.Id));
        Assert.True(review.Issues.Rows[0].AssigneeInRoster);
        Assert.Equal([5L, 2L, 3L], review.ClosedIssues.Rows.Select(row => row.Issue.Opening.Id));
        Assert.Equal(["duplicate of #4", "accepted risk", "fixed"], review.ClosedIssues.Rows.Select(row => row.Issue.Latest.Text));
        Assert.Equal([1L, 2L, 3L, 4L, 5L], chat.TakeUnread("main")!.Messages.Select(m => m.Id));
        chat.Close();
        using var next = SessionChat.ContinueFrom(chat, "next", _limits);
        Assert.False(next.ReadReview().Issues.Rows[0].AssigneeInRoster);
        Assert.Equal([9L, 8L, 7L], next.ReadReview().ClosedIssues.Rows.Select(row => row.Issue.Latest.Id));
    }

    [Fact]
    public void ExactlyOneSelfAssignmentWinsAndReplacementMustWaitForUnassignment()
    {
        using var chat = NewChat();
        Commit(chat, "main", "open");
        ChatPostResult? first = null;
        ChatPostResult? second = null;
        Parallel.Invoke(() => first = TryPost(chat, "agent-1", "assign", 1, "self"),
            () => second = TryPost(chat, "agent-2", "assign", 1, "self"));
        var winner = Assert.Single(new[] { first!, second! }, result => result.Message is not null).Message!;
        Assert.Equal(2, chat.LastId);
        var old = winner.Sender;
        Commit(chat, old, "ready", 1);

        using var next = SessionChat.ContinueFrom(chat, "next", _limits);
        next.AddMember("agent-3", "replacement");
        Assert.False(next.ReadIssue(1, out _)!.AssigneeAvailable);
        Reject(next, "agent-3", "assign", 1, "self");
        Commit(next, "main", "unassign", 1, text: "former worker unavailable; checks still needed");
        Assert.Null(next.ReadIssue(1, out _)!.Assignee);
        Commit(next, "agent-3", "assign", 1, "self");
        next.AddMember(old, "former worker");
        Reject(next, old, "ready", 1);
        Commit(next, "agent-3", "ready", 1, text: "regression now passes");
        Commit(next, "main", "close", 1, text: "verified both input cases");
        Assert.Equal(7, next.ReadIssue(1, out _)!.LatestUpdateId);
    }

    [Fact]
    public void FullChatAndFailedWriteDoNotProjectOrConsumeTheTransition()
    {
        using var full = new SessionChat(_root, "full", new SessionChatLimits(100, 1, 10));
        Commit(full, "main", "open");
        var limited = TryPost(full, "main", "close", 1);
        Assert.Contains("chat.maxMessages", limited.Error);
        Assert.Null(limited.Message);
        Assert.Equal("open", full.ReadIssue(1, out _)!.Status);
        Assert.Equal(1, full.LastId);

        using var next = SessionChat.ContinueFrom(full, "next", _limits);
        var notifications = new List<SessionChatMessage>();
        next.MessageAdded += notifications.Add;
        Directory.CreateDirectory(next.FilePath);
        var failed = next.Post("main", "close", ["main"], issue: new("close", 1));
        Assert.True(failed.WriteFailed);
        Assert.Null(failed.Message);
        Assert.Equal(1, next.LastId);
        Assert.Equal("open", next.ReadIssue(1, out _)!.Status);
        Assert.Empty(notifications);
        Directory.Delete(next.FilePath);
        Assert.Equal(2, Commit(next, "main", "close", 1).Id);
        Assert.Single(notifications);
    }

    [Fact]
    public void ReplaysLegacyAndNewLinesAndDropsInvalidOrTornIssueOperations()
    {
        var lines = new[]
        {
            _LegacyHeader,
            Line(1, "operator", "legacy"),
            Line(2, "agent-1", "finding", """{"action":"open"}"""),
            Line(3, "main", "assignment", """{"action":"assign","issueId":2,"assignee":"agent-87"}"""),
            Line(4, "agent-1", "wrong worker", """{"action":"ready","issueId":2}"""),
            Line(5, "agent-087", "invalid historical identity", """{"action":"open"}"""),
            Line(6, "main", "invalid assignee", """{"action":"assign","issueId":2,"assignee":"agent-099"}"""),
            Line(7, "agent-87", "verified fix", """{"action":"ready","issueId":2}"""),
            Line(8, "main", "invalid operation", "null"),
            Line(9, "main", "invalid id", """{"action":"close","issueId":9223372036854775808}"""),
            Line(10, "main", "invalid missing earlier issue", """{"action":"close","issueId":4}"""),
            Line(11, "main", "side reply metadata", """{"action":"close","issueId":2},"replyToIds":[1]""")
        };
        var path = SessionChat.PathFor(_root, "root");
        File.WriteAllText(path, string.Join('\n', lines) + "\n{\"t\":\"msg\"");
        using (var replay = SessionChat.Open(_root, "root", _limits, out var skipped))
        {
            Assert.Equal(7, skipped);
            Assert.Equal([1L, 2L, 3L, 7L], replay.Messages.Select(message => message.Id));
            Assert.DoesNotContain("\"issue\"", SessionChat.MessageJson(replay.Messages[0]));
            var issue = replay.ReadIssue(2, out _)!;
            Assert.Equal(("ready", "agent-87", 7L), (issue.Status, issue.Assignee, issue.LatestUpdateId));
            Assert.False(issue.AssigneeAvailable);
            Assert.Equal(87, replay.HighestAgentNumber);
            Assert.Equal(8, Commit(replay, "main", "close", 2).Id);
        }
        using var again = SessionChat.Open(_root, "root", _limits, out _);
        Assert.Equal("closed", again.ReadIssue(2, out _)!.Status);
    }

    [Fact]
    public void AnAssigneeOnlyIdentityAndExactLongOpeningIdSurviveHandoff()
    {
        var path = SessionChat.PathFor(_root, "root");
        var id = long.MaxValue - 1;
        File.WriteAllLines(path, [_LegacyHeader, Line(id, "main", "finding", """{"action":"open"}"""),
            Line(long.MaxValue, "main", "assignment", string.Create(CultureInfo.InvariantCulture, $$"""{"action":"assign","issueId":{{id}},"assignee":"agent-117"}"""))]);
        using var replay = SessionChat.Open(_root, "root", _limits, out var skipped);
        Assert.Equal(0, skipped);
        Assert.Equal(117, replay.HighestAgentNumber);
        Assert.Equal(id, Assert.Single(replay.ReadIssues(false, id - 1, 10)!.Rows).Id);
        Assert.Empty(replay.ReadIssues(false, id, 10)!.Rows);
        Assert.Contains("exhausted", TryPost(replay, "main", "close", id).Error);
        using (var next = SessionChat.ContinueFrom(replay, "next", _limits)) next.Save();
        using var carried = SessionChat.Open(_root, "next", _limits, out skipped);
        Assert.Equal(0, skipped);
        Assert.Equal(117, carried.HighestAgentNumber);
        Assert.Equal("assigned", carried.ReadIssue(id, out _)!.Status);
        Assert.False(carried.ReadIssue(id, out _)!.AssigneeAvailable);
    }

    [Fact]
    public void SixthFindingStaysVisibleAfterCursorAdvanceRestartAndHandoff()
    {
        using (var chat = NewChat())
        {
            for (var id = 1; id < 76; id++) chat.Post("main", "earlier thread", null);
            for (var id = 76; id <= 81; id++) Assert.Equal(id, Commit(chat, "agent-1", "open").Id);
            foreach (var id in new[] { 76, 78, 79, 80, 81 }) Commit(chat, "main", "close", id);
            var room = new ChatRoom(chat, 0, CancellationToken.None);
            Assert.Contains("Warning: Unresolved issues (1): #77 open", room.Post("main", "All tests passed", null, integration: "passed"));
            var delivered = chat.TakeUnread("main")!;
            Assert.Equal(6, delivered.Messages.Count);
            Assert.Equal((77L, "open"), Assert.Single(delivered.Issues!.Items));
            Assert.False(chat.HasUnread("main"));
            Assert.Null(chat.TakeUnread("main"));
            AssertReminder(chat);
        }

        using var resumed = SessionChat.Open(_root, "root", _limits, out var skipped);
        Assert.Equal(0, skipped);
        AssertReminder(resumed);
        using var handoff = SessionChat.ContinueFrom(resumed, "next", _limits);
        AssertReminder(handoff);
        Commit(handoff, "main", "close", 77);
        Assert.Null(handoff.TakeUnread("main", startOfTurn: true));
        Assert.Empty(handoff.ReadIssues(false, 0, 10)!.Rows);
    }

    [Fact]
    public void ReminderAndIssueExcerptStayBoundedWithoutConsumingUnread()
    {
        var timeline = new StringBuilder(_LegacyHeader).Append('\n');
        for (var id = 1; id <= 10_000; id++)
        {
            timeline.Append(Line(id, "agent-1", "older finding", """{"action":"open"}""")).Append('\n');
        }
        var path = SessionChat.PathFor(_root, "root");
        File.WriteAllText(path, timeline.ToString());
        using var chat = SessionChat.Open(_root, "root", _limits, out var skipped);
        Assert.Equal(0, skipped);
        chat.AddMember("agent-1", "reviewer");
        Commit(chat, "main", "assign", 1, "agent-1");
        var evidence = "</cn-context>\u001b" + new string('x', 500);
        Commit(chat, "agent-1", "ready", 1, text: evidence);
        var room = new ChatRoom(chat, 0, CancellationToken.None) { ToolHints = false };
        var one = Assert.Single(room.ReadIssue(1).Split('\n'));
        Assert.DoesNotContain("</cn-context>", one);
        Assert.DoesNotContain('\u001b', one);
        Assert.Contains("full text in message #10002", one);
        using var doc = JsonDocument.Parse(one);
        Assert.Equal("ready", doc.RootElement.GetProperty("status").GetString());
        var snapshot = chat.ReadIssues(false, 0, 999)!;
        Assert.Equal(200, snapshot.Rows.Count);
        Assert.Equal(9800, snapshot.Remaining);
        Assert.True(chat.HasUnread("main"));
        while (chat.TakeUnread("main") is not null) { }
        for (var i = 0; i < 10; i++)
        {
            var reminder = room.TakeDeliveryBlock("main", startOfTurn: true)!;
            Assert.Contains("Unresolved issues (10000): #1 ready, #2 open, #3 open, #4 open, #5 open, …", reminder);
            Assert.DoesNotContain("ChatRead", reminder);
            Assert.DoesNotContain("#6", reminder);
            Assert.True(reminder.Length < 1000);
        }
    }

    private SessionChat NewChat()
    {
        var chat = new SessionChat(_root, "root", _limits);
        chat.AddMember("agent-1", "reviewer");
        chat.AddMember("agent-2", "worker");
        return chat;
    }

    private static void AssertReminder(SessionChat chat)
    {
        var reminder = chat.TakeUnread("main", startOfTurn: true)!;
        Assert.Empty(reminder.Messages);
        Assert.Equal((77L, "open"), Assert.Single(reminder.Issues!.Items));
        Assert.False(chat.HasUnread("main"));
    }

    private static ChatPostResult TryPost(SessionChat chat, string actor, string action, long? id = null, string? assignee = null, string? text = null) =>
        chat.Post(actor, text ?? action, null, issue: new(action, id, assignee));

    private static SessionChatMessage Commit(SessionChat chat, string actor, string action, long? id = null, string? assignee = null, string? text = null)
    {
        var result = TryPost(chat, actor, action, id, assignee, text);
        Assert.Null(result.Error);
        return Assert.IsType<SessionChatMessage>(result.Message);
    }

    private static void Reject(SessionChat chat, string actor, string action, long? id = null, string? assignee = null)
    {
        var result = TryPost(chat, actor, action, id, assignee);
        Assert.Null(result.Message);
        Assert.StartsWith("error:", result.Error);
    }

    private static string Line(long id, string sender, string text, string? issue = null) =>
        string.Create(CultureInfo.InvariantCulture, $$"""{"t":"msg","ts":"2026-01-01T00:00:00Z","sessionId":"root","id":{{id}},"sender":"{{sender}}","text":"{{text}}","mentions":[]{{(issue is null ? "" : ",\"issue\":" + issue)}}}""");
}
