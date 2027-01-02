using System.Globalization;

namespace CodeNinja.Session;

public sealed partial class SessionChat
{
    // Kept in message order so a page or reminder needn't scan the full session history.
    private readonly List<SessionChatMessage> _openRequests = [];

    public IReadOnlyList<SessionChatMessage> OpenRequests()
    {
        lock (_lock)
        {
            return _openRequests.ToArray();
        }
    }

    // Called after a successful append, or while replaying committed history on resume or handoff.
    private void AddCommittedMessage(SessionChatMessage message, string? integration = null)
    {
        _messages.Add(message);
        if (message.Sender == "verify" && !message.IsQuestion) _notices.Add(new("build notice", message));
        if (integration is not null) _reports.Add(new(integration, message));
        if (message.Issue is { } issue)
        {
            ApplyIssue(message, issue);
        }
        else if (message.Request)
        {
            _openRequests.Add(message);
        }
        else if (message.Resolves is { } id)
        {
            _openRequests.RemoveAll(m => m.Id == id);
        }
    }

    private IReadOnlyList<long> RequestPreview()
    {
        // One extra ID lets the renderer indicate that the list is truncated.
        return _openRequests.Take(ChatDelivery.RequestPreviewLimit + 1).Select(m => m.Id).ToArray();
    }

    private string? ValidateRequest(string sender, bool request, long? resolves)
    {
        if (request && (!sender.StartsWith(AgentPrefix, StringComparison.Ordinal) || resolves.HasValue))
        {
            return "error: only a sub-agent can open a request, separately from resolving one";
        }

        if (resolves is not { } id)
        {
            return null;
        }

        var index = _openRequests.FindIndex(m => m.Id == id);
        if (index < 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"error: the session chat has no open request #{id}");
        }

        return sender == MainAgent || sender == _openRequests[index].Sender
            ? null
            : "error: only main or the original requester can resolve a request";
    }
}
