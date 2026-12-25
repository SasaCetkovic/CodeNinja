using System.Globalization;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

internal closed record ClaudeChatRequest;

internal sealed record ClaudeChatPost(string Text, IReadOnlyList<string> Mentions) : ClaudeChatRequest;

internal sealed record ClaudeChatRead(long After, int Limit) : ClaudeChatRequest;

internal static class ClaudeChatCommand
{
    public const string Name = "codeninja-chat";

    public const string Usage = "error: usage: codeninja-chat post [--mention <agent>]... <text> | codeninja-chat read [--after <id>] [--limit <n>]";

    private const int _MaxReadLimit = 200;

    /// <summary>
    ///     The <c>PreToolUse</c> hook must intercept even malformed commands like <c>codeninja-chat;echo x</c>
    ///     so they never reach the shell.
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
