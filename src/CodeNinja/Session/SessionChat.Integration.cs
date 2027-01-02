using System.Text.Json;

namespace CodeNinja.Session;

public sealed partial class SessionChat
{
    private long _lastLoadedIntegrationId;
    private (string Status, string Text)? _latestVerification;

    // Display only committed reports and public build notices, never raw Verify results.
    internal (string Status, string Text)? LatestVerification
    {
        get { lock (_lock) return _latestVerification; }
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
            message.Id == _lastLoadedIntegrationId || root.GetProperty("id").GetInt64() != message.Id ||
            root.GetProperty("sessionId").GetString() != SessionId || ReadTime(root) != message.Timestamp ||
            string.IsNullOrWhiteSpace(message.Text) || root.GetProperty("summary").GetString() != message.Text ||
            root.GetProperty("result").GetString() is not { } result || ValidateIntegration(message.Sender, result) is not null)
        {
            return false;
        }

        _lastLoadedIntegrationId = message.Id;
        _latestVerification = (result, message.Text);
        return true;
    }
}
