using System.Globalization;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

internal closed record InteractiveChatRequest;

internal sealed record InteractiveChatPost(string Text, IReadOnlyList<string> Mentions, bool Request = false, long? Resolves = null) : InteractiveChatRequest;

internal sealed record InteractiveChatRead(long After, int Limit, bool RequestsOnly = false, int? ClaimsOffset = null) : InteractiveChatRequest;

internal sealed record InteractiveChatClaim(string Action, string Path, string? To = null) : InteractiveChatRequest;

internal static class InteractiveChatCommand
{
    public const string Name = "codeninja-chat";

    public const string Usage = "error: usage: codeninja-chat post [--mention <agent>]... [--request | --resolves <id> | --resolves=<id>] [--] <text> | " +
                                "codeninja-chat read [--after <id>] [--limit <n>] [--requests-only | --claims-offset <n>] | " +
                                "codeninja-chat claim <path> | codeninja-chat release <path> | codeninja-chat transfer <path> <agent>";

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

    public static InteractiveChatRequest? Parse(string command)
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
            "claim" or "release" when rest is [var path] => new InteractiveChatClaim(verb, path),
            "transfer" when rest is [var path, var to] => new InteractiveChatClaim(verb, path, to),
            _ => null
        };
    }

    public static string Run(ChatRoom room, string agent, string command)
    {
        ArgumentNullException.ThrowIfNull(room);

        return Parse(command) switch
        {
            InteractiveChatPost post => room.Post(agent, post.Text, post.Mentions, request: post.Request, resolves: post.Resolves),
            InteractiveChatRead read => room.Read(agent, read.After, read.Limit, requestsOnly: read.RequestsOnly, claimsOffset: read.ClaimsOffset),
            InteractiveChatClaim claim => room.Claims.Change(agent, claim.Action, claim.Path, claim.To, room.Chat),
            null => Usage
        };
    }

    private static InteractiveChatPost? ParsePost(List<string> words)
    {
        var mentions = new List<string>();
        var request = false;
        long? resolves = null;
        var i = 0;
        while (i < words.Count)
        {
            var word = words[i];
            if (word == "--")
            {
                i++;

                break;
            }

            if (word == "--request" && !request && resolves is null)
            {
                request = true;
                i++;

                continue;
            }

            if (word == "--resolves" || word.StartsWith("--resolves=", StringComparison.Ordinal))
            {
                if (request || resolves is not null || i + 1 >= words.Count)
                {
                    return null;
                }

                var value = word == "--resolves" ? words[++i] : word["--resolves=".Length..];
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < 1)
                {
                    return null;
                }

                resolves = id;
                i++;

                continue;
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

        return i < words.Count ? new InteractiveChatPost(string.Join(' ', words.Skip(i)), mentions, request, resolves) : null;
    }

    private static InteractiveChatRead? ParseRead(List<string> words)
    {
        long after = 0;
        long limit = ChatTools.DefaultReadLimit;
        var requestsOnly = false;
        int? claimsOffset = null;
        for (var i = 0; i < words.Count; i++)
        {
            var option = words[i];
            if (option == "--requests-only" && !requestsOnly)
            {
                requestsOnly = true;

                continue;
            }

            if (i + 1 >= words.Count || !long.TryParse(words[i + 1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }

            i++;
            switch (option)
            {
                case "--after":
                    after = value;

                    break;
                case "--limit":
                    limit = value;

                    break;
                case "--claims-offset" when claimsOffset is null && value is >= 0 and <= int.MaxValue:
                    claimsOffset = (int)value;

                    break;
                default:
                    return null;
            }
        }

        if (requestsOnly && claimsOffset is not null)
        {
            return null;
        }

        return new InteractiveChatRead(Math.Max(0, after), (int)Math.Clamp(limit, 1, _MaxReadLimit), requestsOnly, claimsOffset);
    }
}
