namespace CodeNinja.Session;

public sealed partial class SessionChat
{
    internal sealed record ReviewPage<T>(IReadOnlyList<T> Rows, int Total);
    internal sealed record ReviewIssue(IssueState Issue, bool AssigneeInRoster);
    internal sealed record ReviewSnapshot(
        ReviewPage<ReviewIssue> Issues,
        ReviewPage<ReviewIssue> ClosedIssues,
        ReviewPage<Verification> VerificationReports,
        ReviewPage<Verification> BuildNotices,
        (string Status, string Text)? LatestVerification);

    // Capture immutable rows and totals together. The panel checks live pane state only after this lock is released.
    internal ReviewSnapshot ReadReview()
    {
        lock (_lock)
        {
            ReviewIssue Finding(IssueState issue) => new(issue, issue.Assignee is { } id && _members.Exists(member => member.Id == id));
            return new ReviewSnapshot(
                new(_unresolvedIssues.Values.Take(20).Select(Finding).ToArray(), _unresolvedIssues.Count),
                new(_closedIssues.TakeLast(20).Reverse().Select(Finding).ToArray(), _closedIssues.Count),
                new(_reports.TakeLast(12).Reverse().ToArray(), _reports.Count),
                new(_notices.TakeLast(12).Reverse().ToArray(), _notices.Count),
                LatestVerification);
        }
    }
}
