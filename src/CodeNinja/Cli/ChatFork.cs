using System.Globalization;
using System.Text;
using CodeNinja.Session;

namespace CodeNinja.Cli;

internal static class ChatFork
{
    public const int MaxHistoryMessages = 50;

    /// <summary>Keep side questions out of <c>main</c>'s transcript.</summary>
    public static string Prompt(string rosterLine, IReadOnlyList<SessionChatMessage> history, SessionChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(rosterLine);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(message);

        var block = new StringBuilder("<cn-context kind=\"chat\">\n").Append(rosterLine).Append('\n');
        var includedTarget = false;
        foreach (var entry in history)
        {
            block.Append(SessionChat.MessageJson(entry)).Append('\n');
            if (entry.Id == message.Id)
            {
                includedTarget = true;
            }
        }

        if (!includedTarget)
        {
            block.Append(SessionChat.MessageJson(message)).Append('\n');
        }

        block.Append("</cn-context>\n");
        block.Append(CultureInfo.InvariantCulture,
            $"The operator sent message #{message.Id} in the session chat above. ");
        block.Append(
            "This is a side question on main's behalf: answer it directly and concisely in plain text from this conversation and the session chat. " +
            "You cannot call tools (including ChatPost); your reply will be posted to the session chat automatically as main, and nothing here changes main's conversation. " +
            "Do not claim to have edited files or run commands.");

        return block.ToString();
    }

    public static string FitMessage(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text) || maxChars <= 0)
        {
            return string.Empty;
        }

        var trimmed = text.Trim();
        if (trimmed.Length <= maxChars)
        {
            return trimmed;
        }

        return maxChars == 1 ? trimmed[..1] : trimmed[..(maxChars - 1)].TrimEnd() + "…";
    }

    public static string NoReplyLine(string? reason = null)
    {
        return string.IsNullOrWhiteSpace(reason) ? "! main could not reply" : "! main could not reply: " + reason;
    }
}
