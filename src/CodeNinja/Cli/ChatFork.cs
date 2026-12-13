using System.Globalization;
using System.Text;
using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>
///     Text helpers for <c>main</c>'s ephemeral side replies to operator chat messages (like <c>/btw</c>): the fork's user
///     message, fitting a reply within <c>chat.maxMessageChars</c>, and the chat pane's notice when <c>main</c> could not
///     reply. Pure, so it is tested on its own.
/// </summary>
internal static class ChatFork
{
    /// <summary>How many recent chat entries the fork's user message carries for chat context.</summary>
    public const int MaxHistoryMessages = 50;

    /// <summary>
    ///     The fork's user message: a <c>&lt;cn-context kind="chat"&gt;</c> block with <paramref name="rosterLine" /> and
    ///     the recent <paramref name="history" /> entries up to <paramref name="message" /> (each formatted with
    ///     <see cref="SessionChat.MessageJson" />), followed by instructions to answer the operator's message directly in
    ///     plain text without calling tools. Never persisted in <c>main</c>'s transcript.
    /// </summary>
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

    /// <summary>
    ///     Trims <paramref name="text" /> and fits it within <paramref name="maxChars" /> characters (ending with an ellipsis
    ///     when shortened); returns an empty string when <paramref name="text" /> is null or whitespace.
    /// </summary>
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

    /// <summary>
    ///     The chat pane's notice when <c>main</c>'s side fork could not reply: <c>! main could not reply</c>, or with
    ///     <paramref name="reason" /> when one explains why it could not be posted.
    /// </summary>
    public static string NoReplyLine(string? reason = null)
    {
        return string.IsNullOrWhiteSpace(reason) ? "! main could not reply" : "! main could not reply: " + reason;
    }
}
