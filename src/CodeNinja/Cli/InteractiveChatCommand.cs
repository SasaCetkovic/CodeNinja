using System.Globalization;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

internal closed record InteractiveChatRequest;

internal sealed record InteractiveChatPost(
    string Text,
    IReadOnlyList<string> Mentions,
    bool Request = false,
    long? Resolves = null,
    ChatIssueOperation? Issue = null) : InteractiveChatRequest;

internal sealed record InteractiveChatRead(
    long After,
    int Limit,
    bool RequestsOnly = false,
    int? ClaimsOffset = null,
    string? Issues = null,
    long? IssueId = null) : InteractiveChatRequest;

internal sealed record InteractiveChatClaim(string Action, string Path, string? To = null) : InteractiveChatRequest;

internal static class InteractiveChatCommand
{
    public const string Name = "codeninja-chat";

    public const string Usage = "error: usage: codeninja-chat post [--mention <agent>]... [--request | --resolves <id> | --resolves=<id> | " +
                                "--issue open | --issue assign --issue-id <id> --assignee self | --issue ready --issue-id <id>] [--] <text> | " +
                                "codeninja-chat read [--after <id>] [--limit <n>] [--requests-only | --claims-offset <n> | --issues open|all] | " +
                                "codeninja-chat read --issue-id <id> | codeninja-chat claim <path> | codeninja-chat release <path> | codeninja-chat transfer <path> <agent>";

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

    private static string? BlockedSequence(string command) => command.Contains("$(", StringComparison.Ordinal) ? "$(" : command.Contains('`') ? "`" : null;

    public static InteractiveChatRequest? Parse(string command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (BlockedSequence(command) is not null || BashReadOnlyCheck.Tokenize(command.Trim()) is not [Name, var verb, .. var rest])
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

    public static string Run(ChatRoom room, string agent, string command) => Run(room, agent, command, out _);

    public static string Run(ChatRoom room, string agent, string command, out string operation)
    {
        ArgumentNullException.ThrowIfNull(room);
        ArgumentNullException.ThrowIfNull(command);
        if (BlockedSequence(command) is { } sequence)
        {
            operation = "malformed";
            var rejected = sequence == "`" ? "backticks (`)" : "$(";
            return $"error: codeninja-chat does not accept {rejected}, even inside quotes. Use plain text without Markdown code spans or shell substitutions.";
        }

        var parsed = Parse(command);
        operation = parsed switch
        {
            InteractiveChatPost => "post",
            InteractiveChatRead => "read",
            InteractiveChatClaim claim => claim.Action,
            null => "malformed"
        };
        return parsed switch
        {
            InteractiveChatPost { Issue: not null } when agent == SessionChat.MainAgent => "error: the interactive relay cannot act as main on issues",
            InteractiveChatPost post => room.Post(agent, post.Text, post.Mentions, request: post.Request, resolves: post.Resolves, issue: post.Issue),
            InteractiveChatRead { IssueId: { } id } => room.ReadIssue(id),
            InteractiveChatRead { Issues: { } filter } read => room.ReadIssues(filter == "all", read.After, read.Limit, interactive: true),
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
        string? issue = null;
        long? issueId = null;
        string? assignee = null;
        var i = 0;
        while (i < words.Count)
        {
            var word = words[i];
            if (word == "--")
            {
                i++;
                break;
            }

            if (!word.StartsWith("--", StringComparison.Ordinal)) break;
            i++;
            var (option, value) = PostOption(word, words, ref i);
            switch (option)
            {
                case "--request" when !request:
                    request = true;
                    break;
                case "--resolves" when resolves is null && TryPositiveId(value, out var requestId):
                    resolves = requestId;
                    break;
                case "--mention" when value is not null:
                    mentions.Add(value);
                    break;
                case "--issue" when issue is null && value is ("open" or "assign" or "unassign" or "ready" or "close"):
                    issue = value;
                    break;
                case "--issue-id" when issueId is null && TryPositiveId(value, out var target):
                    issueId = target;
                    break;
                case "--assignee" when assignee is null && value is not null:
                    assignee = value;
                    break;
                default:
                    return null;
            }
        }

        if (i == words.Count || !ValidPostOptions(request, resolves, issue, issueId, assignee)) return null;
        return new InteractiveChatPost(string.Join(' ', words.Skip(i)), mentions, request, resolves,
            issue is null ? null : new ChatIssueOperation(issue, issueId, assignee));
    }

    private static (string Option, string? Value) PostOption(string word, List<string> words, ref int index)
    {
        if (word.StartsWith("--resolves=", StringComparison.Ordinal)) return ("--resolves", word["--resolves=".Length..]);
        if (word.StartsWith("--mention=", StringComparison.Ordinal)) return ("--mention", word["--mention=".Length..]);
        return word is "--resolves" or "--mention" or "--issue" or "--issue-id" or "--assignee"
            ? (word, index < words.Count ? words[index++] : null)
            : (word, null);
    }

    private static bool ValidPostOptions(bool request, long? resolves, string? issue, long? issueId, string? assignee)
    {
        if (issue is null) return issueId is null && assignee is null && (!request || resolves is null);
        if (request || resolves is not null) return false;
        return issue switch
        {
            "open" => issueId is null && assignee is null,
            "assign" => issueId is not null && assignee is not null,
            _ => issueId is not null && assignee is null
        };
    }

    private static InteractiveChatRead? ParseRead(List<string> words)
    {
        long? after = null;
        long? limit = null;
        string? issues = null;
        long? issueId = null;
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

            if (++i >= words.Count) return null;
            var raw = words[i];
            if (option == "--issues" && issues is null && raw is ("open" or "all"))
            {
                issues = raw;
                continue;
            }

            if (!long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)) return null;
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
                case "--issue-id" when issueId is null && TryPositiveId(raw, out _):
                    issueId = value;
                    break;
                default:
                    return null;
            }
        }

        if (issueId is not null && words.Count != 2 || requestsOnly && claimsOffset is not null ||
            issues is not null && (claimsOffset is not null || requestsOnly || after < 0 || limit is < 1 or > _MaxReadLimit)) return null;
        return new InteractiveChatRead(Math.Max(0, after ?? 0), (int)Math.Clamp(limit ?? ChatTools.DefaultReadLimit, 1, _MaxReadLimit),
            requestsOnly, claimsOffset, issues, issueId);
    }

    private static bool TryPositiveId(string? value, out long id) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
}
