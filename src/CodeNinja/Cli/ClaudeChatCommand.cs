using System.Globalization;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

/// <summary>A <c>codeninja-chat</c> command, parsed: a post or a read, the closed hierarchy's only cases.</summary>
internal closed record ClaudeChatRequest;

/// <summary><c>codeninja-chat post</c>: the text (its words joined by one space) and the agents it mentions.</summary>
internal sealed record ClaudeChatPost(string Text, IReadOnlyList<string> Mentions) : ClaudeChatRequest;

/// <summary><c>codeninja-chat read</c>: the messages after <paramref name="After" />, at most <paramref name="Limit" />.</summary>
internal sealed record ClaudeChatRead(long After, int Limit) : ClaudeChatRequest;

/// <summary>
///     The session chat's shell commands for an interactive <c>claude</c> child, which its <c>PreToolUse</c> hook answers so
///     that they never run: <c>codeninja-chat post [--mention &lt;agent&gt;]… [--] &lt;text…&gt;</c> posts as the child
///     (<see cref="ChatRoom.Post" />), and <c>codeninja-chat read [--after &lt;id&gt;] [--limit &lt;n&gt;]</c> reads
///     (<see cref="ChatRoom.Read" />, the limit 50 when unset and kept from 1 to 200). The command is split into words by
///     the POSIX tokenizer of the read-only check (<see cref="BashReadOnlyCheck.Tokenize" />); one it cannot split (an
///     unquoted <c>;</c>, <c>|</c>, <c>&amp;</c>, a redirection, a line break) or holding <c>$(</c> or a backtick, and any
///     other shape, is the <see cref="Usage" /> error.
/// </summary>
internal static class ClaudeChatCommand
{
    /// <summary>The command's name, its first word.</summary>
    public const string Name = "codeninja-chat";

    /// <summary>The result of a command that is no post or read.</summary>
    public const string Usage = "error: usage: codeninja-chat post [--mention <agent>]... <text> | codeninja-chat read [--after <id>] [--limit <n>]";

    private const int _MaxReadLimit = 200;

    /// <summary>
    ///     Whether <paramref name="command" /> is a chat command: its text starts with <see cref="Name" /> followed by its end
    ///     or a character that cannot continue the name (not a letter, digit, <c>-</c> or <c>_</c>), as in
    ///     <c>codeninja-chat;echo x</c>, or its first word is <see cref="Name" /> once quotes are removed.
    /// </summary>
    public static bool IsChatCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        var trimmed = command.TrimStart();
        if (trimmed.StartsWith(Name, StringComparison.Ordinal) &&
            (trimmed.Length == Name.Length || trimmed[Name.Length] is not ('-' or '_') && !char.IsLetterOrDigit(trimmed[Name.Length])))
        {
            return true;
        }

        return BashReadOnlyCheck.Tokenize(trimmed) is [Name, ..];
    }

    /// <summary>The post or read <paramref name="command" /> asks for; null for the usage error.</summary>
    public static ClaudeChatRequest? Parse(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Contains("$(", StringComparison.Ordinal) || command.Contains('`') ||
            BashReadOnlyCheck.Tokenize(command.Trim()) is not [Name, var verb, .. var rest])
        {
            return null;
        }

        return verb switch
        {
            "post" => ParsePost(rest),
            "read" => ParseRead(rest),
            _ => null
        };
    }

    /// <summary>The result text of <paramref name="command" /> run as <paramref name="agent" /> in <paramref name="room" />.</summary>
    public static string Run(ChatRoom room, string agent, string command)
    {
        ArgumentNullException.ThrowIfNull(room);

        return Parse(command) switch
        {
            ClaudeChatPost post => room.Post(agent, post.Text, post.Mentions),
            ClaudeChatRead read => room.Read(agent, read.After, read.Limit),
            null => Usage
        };
    }

    /// <summary>The options, each <c>--mention &lt;agent&gt;</c>, then an optional <c>--</c>, then at least one word of text.</summary>
    private static ClaudeChatPost? ParsePost(List<string> words)
    {
        var mentions = new List<string>();
        var i = 0;
        while (i < words.Count)
        {
            var word = words[i];
            if (word == "--")
            {
                i++;

                break;
            }

            if (word == "--mention")
            {
                if (i + 1 >= words.Count)
                {
                    return null;
                }

                mentions.Add(words[i + 1]);
                i += 2;

                continue;
            }

            if (word.StartsWith("--mention=", StringComparison.Ordinal))
            {
                mentions.Add(word["--mention=".Length..]);
                i++;

                continue;
            }

            // Any other option before the text is a mistake; text that starts with -- follows a --.
            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                return null;
            }

            break;
        }

        return i < words.Count ? new ClaudeChatPost(string.Join(' ', words.Skip(i)), mentions) : null;
    }

    /// <summary><c>--after &lt;id&gt;</c> and <c>--limit &lt;n&gt;</c>, each an integer, in either order.</summary>
    private static ClaudeChatRead? ParseRead(List<string> words)
    {
        long after = 0;
        long limit = ChatTools.DefaultReadLimit;
        for (var i = 0; i < words.Count; i += 2)
        {
            if (i + 1 >= words.Count || !long.TryParse(words[i + 1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }

            switch (words[i])
            {
                case "--after":
                    after = value;

                    break;
                case "--limit":
                    limit = value;

                    break;
                default:
                    return null;
            }
        }

        return new ClaudeChatRead(Math.Max(0, after), (int)Math.Clamp(limit, 1, _MaxReadLimit));
    }
}
