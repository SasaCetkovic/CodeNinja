using System.Text.Json;

namespace CodeNinja.Session;

public sealed partial class SessionChat
{
    internal sealed record Verification(string Status, SessionChatMessage Message);

    // Both indexes are in committed message order. Raw Verify results aren't chat records.
    private readonly List<Verification> _reports = [];
    private readonly List<Verification> _notices = [];

    internal (string Status, string Text)? LatestVerification
    {
        get
        {
            lock (_lock)
            {
                var report = _reports.LastOrDefault();
                var notice = _notices.LastOrDefault();
                var latest = (report?.Message.Id ?? 0) > (notice?.Message.Id ?? 0) ? report : notice;
                return latest is null ? null : (latest.Status, latest.Message.Text);
            }
        }
    }

    // Rejoin companions for handoff without inferring results from the text of ordinary posts.
    private IEnumerable<(SessionChatMessage Message, string? Integration)> MessagesWithReports()
    {
        var index = 0;
        foreach (var message in _messages)
        {
            var linked = index < _reports.Count && _reports[index].Message.Id == message.Id;
            yield return (message, linked ? _reports[index++].Status : null);
        }
    }

    private string? ValidateIntegration(string sender, string? integration)
    {
        if (integration is null)
        {
            return null;
        }

        if (sender != MainAgent)
        {
            return "error: only main can report integration results";
        }

        return integration is "passed" or "failed" or "partial" or "not_run"
            ? null
            : "error: integration must be passed, failed, partial or not_run";
    }

    private void WriteIntegration(Stream lines, SessionChatMessage message, string integration)
    {
        WriteEvent(lines, message.Timestamp, writer =>
        {
            writer.WriteString("t", "integration");
            writer.WriteString("sessionId", SessionId);
            writer.WriteNumber("id", message.Id);
            writer.WriteString("result", integration);
            writer.WriteString("summary", message.Text);
        });
    }

    // The event shares the post's append and id. Only the post participates in delivery.
    private bool LoadIntegration(JsonElement root)
    {
        if (_messages.Count == 0 || _messages[^1] is not { IsQuestion: false, AgentReply: false, Issue: null } message ||
            message.Id == _reports.LastOrDefault()?.Message.Id || root.GetProperty("id").GetInt64() != message.Id ||
            root.GetProperty("sessionId").GetString() != SessionId || ReadTime(root) != message.Timestamp ||
            string.IsNullOrWhiteSpace(message.Text) || root.GetProperty("summary").GetString() != message.Text ||
            root.GetProperty("result").GetString() is not { } result || ValidateIntegration(message.Sender, result) is not null)
        {
            return false;
        }

        _reports.Add(new(result, message));
        return true;
    }
}
