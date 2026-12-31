using System.Globalization;
using System.Text.Json;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     Keep settings and the roster out of tool definitions so the prompt prefix stays byte-stable.
///     Bind the sender to the tool so an agent cannot post as another agent.
/// </summary>
internal static class ChatTools
{
    public const string PostName = "ChatPost";
    public const string ReadName = "ChatRead";

    public const int DefaultReadLimit = 50;

    private const string _PostDescription =
        "Post a message to the session chat, which every agent of this session shares: main (the root agent), agent-<n> (each sub-agent, n as in its id) and operator (the human). " +
        "Name agents in mentions (main or agent-<n>, a leading @ is fine; operator cannot be mentioned) to wake one that is idle; a running agent is never interrupted. " +
        "A post is stored, not delivered at once: each agent gets the messages it has not read with its next tool result or message. " +
        "Mentions wake only a limited number of runs between the operator's inputs; a mention over the limit wakes no one, and its message waits unread. " +
        "main is never woken in a one-shot run: it reads new messages with its next tool result. " +
        "ChatRead lists the agents. Mention main for questions, not routine updates. Sub-agents: set request=true for a dependency main should track; use RequestInput instead if you need an answer before continuing. " +
        "Use issue_action=open for a new finding needing disposition, with evidence and impact. Main can assign, unassign or close it; a delegated child can take an open issue with assignee=self and mark its assignment ready with verification or a gap. " +
        "Issue updates mention nobody automatically. Main: check unresolved issues before reporting final verification with integration and supporting text. For advisory file ownership, use file_action instead of posting a message.";

    private const string _ReadDescription =
        "Read the session chat, which every agent of this session shares: main (the root agent), agent-<n> (each sub-agent) and operator (the human). " +
        "Returns the roster, open requests and messages after after_id, oldest first, at most limit. The first page previews active file claims; use claims_offset to page them separately. " +
        "Use issues=open for all unresolved issues (including assigned and ready) or issues=all for all statuses, paged by opening ID. Use issue_id alone for one row. Issue reads do not acknowledge unread messages. " +
        "Unread messages also arrive with your next tool result or message. Mentions in ChatPost wake an idle agent, but only a limited number of runs between the operator's inputs; " +
        "main is never woken in a one-shot run.";

    private const string _PostSchema = """
                                       {"type":"object","properties":{
                                         "text":{"type":"string","description":"Required message, except for file_action."},
                                         "mentions":{"type":"array","items":{"type":"string"},"description":"Agents to notify: main or agent-<n>."},
                                         "request":{"type":"boolean","description":"Sub-agent: open a nonblocking request for main (automatically mentions main)."},
                                         "resolves":{"type":"integer","minimum":1,"description":"Main or the requester: close this open request ID with the posted outcome."},
                                         "integration":{"type":"string","enum":["passed","failed","partial","not_run"],"description":"Main only: integration result. Include checks run, results and gaps in text."},
                                         "file_action":{"type":"string","enum":["claim","transfer","release"],"description":"Atomic advisory claim in this live chat. Use with path and no message fields. Only the owner may release or transfer."},
                                         "path":{"type":"string","description":"One project-relative file for file_action."},
                                         "to":{"type":"string","description":"New owner from the roster, required for transfer only."},
                                         "issue_action":{"type":"string","enum":["open","assign","unassign","ready","close"],"description":"Issue transition. Requires text; use separately from requests, integration and file actions."},
                                         "issue_id":{"type":"integer","minimum":1,"maximum":9223372036854775807,"description":"Opening message ID; required for issue updates and omitted for open."},
                                         "assignee":{"type":"string","description":"Only for issue assignment. Main names a live member; a child uses self to take unassigned work."}
                                       },"additionalProperties":false}
                                       """;

    private const string _ReadSchema = """
                                       {"type":"object","properties":{
                                         "requests_only":{"type":"boolean","description":"Only unresolved requests for main, even if already read. Does not advance the chat cursor."},
                                         "claims_offset":{"type":"integer","minimum":0,"maximum":2147483647,"description":"Return only active file claims in path order, starting at this zero-based offset. Ignores after_id, does not advance the chat cursor and cannot be combined with requests_only=true."},
                                         "issues":{"type":"string","enum":["open","all"],"description":"Issues only (open includes assigned and ready); pages by opening ID, without advancing the unread cursor. Separate from claims, requests and issue_id."},
                                         "issue_id":{"type":"integer","minimum":1,"maximum":9223372036854775807,"description":"Find a single issue by opening message ID. Use without other fields."},
                                         "after_id":{"type":"integer","minimum":0,"maximum":9223372036854775807,"description":"Return entries with a higher ID; 0 for all."},
                                         "limit":{"type":"integer","minimum":1,"maximum":200,"description":"The most messages, claims or issues to return; 50 when omitted."}
                                       },"additionalProperties":false}
                                       """;

    public static bool IsChatTool(string name)
    {
        return name is PostName or ReadName;
    }

    // Posting must work even in read-only mode.
    public static ToolFunction Post(string agent, Func<ChatRoom?> room, bool toolHints = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);
        ArgumentNullException.ThrowIfNull(room);

        return new ToolFunction(
            PostName,
            toolHints ? _PostDescription : "Post a message to the shared session chat. Mention idle agents by id to wake them.",
            _PostSchema,
            ToolAccess.Read,
            (arguments, _) =>
            {
                if (room() is not { } current)
                {
                    return Task.FromResult("error: the session chat is closed");
                }

                return Task.FromResult(Post(current, agent, arguments));
            });
    }

    public static ToolFunction Read(string agent, Func<ChatRoom?> room, bool toolHints = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);
        ArgumentNullException.ThrowIfNull(room);

        return new ToolFunction(
            ReadName,
            toolHints ? _ReadDescription : "Read the session chat roster and messages after after_id, oldest first, up to limit.",
            _ReadSchema,
            ToolAccess.Read,
            (arguments, _) =>
            {
                if (room() is not { } current)
                {
                    return Task.FromResult("error: the session chat is closed");
                }

                return Task.FromResult(Read(current, agent, arguments));
            });
    }

    private static string Read(ChatRoom room, string agent, AIFunctionArguments arguments)
    {
        if (arguments.ContainsKey("issue_id"))
        {
            if (arguments.Count != 1) return "error: issue_id lookup cannot be combined with any other read field";
            return TryId(arguments, "issue_id", out var id) && id > 0
                ? room.ReadIssue(id)
                : "error: issue_id must be a positive 64-bit integer";
        }

        var afterId = 0L;
        if (arguments.ContainsKey("after_id") && (!TryId(arguments, "after_id", out afterId) || afterId < 0))
        {
            return "error: after_id must be a non-negative 64-bit integer";
        }

        if (arguments.ContainsKey("issues"))
        {
            return ReadIssues(room, arguments, afterId);
        }

        int? claimsOffset = null;
        if (arguments.ContainsKey("claims_offset"))
        {
            if (!int.TryParse(ToolArgs.GetString(arguments, "claims_offset"), NumberStyles.Float, CultureInfo.InvariantCulture, out var offset))
            {
                return "error: claims_offset must be a non-negative integer";
            }

            claimsOffset = offset;
        }

        var limit = Math.Clamp(ToolArgs.GetInt(arguments, "limit") ?? DefaultReadLimit, 1, 200);
        return room.Read(agent, afterId, limit, ToolArgs.GetBool(arguments, "requests_only") == true, claimsOffset);
    }

    private static string ReadIssues(ChatRoom room, AIFunctionArguments arguments, long afterId)
    {
        if (arguments.Keys.Any(key => key is not ("issues" or "after_id" or "limit")))
        {
            return "error: issues cannot be combined with other filters";
        }

        var issues = LiteralString(arguments, "issues");
        if (issues is not ("open" or "all")) return "error: issues must be open or all";

        var limit = (long)DefaultReadLimit;
        if (arguments.ContainsKey("limit") && (!TryId(arguments, "limit", out limit) || limit is < 1 or > 200))
        {
            return "error: issue page limit must be an integer from 1 to 200";
        }

        return room.ReadIssues(issues == "all", afterId, (int)limit);
    }

    internal static bool IsFileAction(AIFunctionArguments arguments) =>
        arguments.ContainsKey("file_action") || arguments.ContainsKey("path") || arguments.ContainsKey("to");

    private static bool IsIssueAction(AIFunctionArguments arguments) =>
        arguments.ContainsKey("issue_action") || arguments.ContainsKey("issue_id") || arguments.ContainsKey("assignee");

    private static string Post(ChatRoom room, string agent, AIFunctionArguments arguments)
    {
        if (IsIssueAction(arguments))
        {
            return PostIssue(room, agent, arguments);
        }

        if (IsFileAction(arguments))
        {
            if (arguments.Keys.Any(key => key is not ("file_action" or "path" or "to")))
            {
                return "error: file_action must be separate from a message";
            }

            return room.Claims.Change(agent, ToolArgs.GetString(arguments, "file_action") ?? "", ToolArgs.GetString(arguments, "path") ?? "",
                ToolArgs.GetString(arguments, "to"), room.Chat);
        }

        var request = ToolArgs.GetBool(arguments, "request");
        if (arguments.ContainsKey("request") && request is null)
        {
            return "error: request must be a boolean";
        }

        long? resolves = null;
        if (arguments.ContainsKey("resolves"))
        {
            // JSON Schema accepts 1.0 and 1e0 as integers. Parse exactly, without rounding via double.
            if (!long.TryParse(ToolArgs.GetString(arguments, "resolves"), NumberStyles.Float, CultureInfo.InvariantCulture, out var id) || id < 1)
            {
                return "error: resolves must be a positive request id";
            }
            resolves = id;
        }

        return room.Post(agent, ToolArgs.GetString(arguments, "text") ?? string.Empty, Mentions(arguments),
            request == true, resolves, ToolArgs.GetString(arguments, "integration"));
    }

    private static string PostIssue(ChatRoom room, string agent, AIFunctionArguments arguments)
    {
        if (arguments.Keys.Any(key => key is not ("issue_action" or "issue_id" or "assignee" or "text" or "mentions")))
        {
            return "error: issue operations must be separate from requests, integration and file actions";
        }

        if (LiteralString(arguments, "issue_action") is not { } action) return "error: issue_action is required for an issue operation";
        if (LiteralString(arguments, "text") is not { } text) return "error: issue operations require nonblank text";

        long? issueId = null;
        if (arguments.ContainsKey("issue_id"))
        {
            if (!TryId(arguments, "issue_id", out var id) || id < 1) return "error: issue_id must be a positive 64-bit integer";
            issueId = id;
        }

        var assignee = LiteralString(arguments, "assignee");
        if (arguments.ContainsKey("assignee") && assignee is null) return "error: assignee must be a string";
        var mentions = Mentions(arguments);
        if (arguments.ContainsKey("mentions") && mentions is null) return "error: mentions must be an array of agent IDs";
        return room.Post(agent, text, mentions, issue: new ChatIssueOperation(action, issueId, assignee));
    }

    private static string? LiteralString(AIFunctionArguments arguments, string key) =>
        arguments.TryGetValue(key, out var value) ? value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        } : null;

    private static bool TryId(AIFunctionArguments arguments, string key, out long id)
    {
        // JSON Schema accepts 1.0 and 1e0 as integers. Parse the original number, never a double approximation.
        id = 0;
        if (!arguments.TryGetValue(key, out var value) ||
            value is not (JsonElement { ValueKind: JsonValueKind.Number } or int or long or uint or ulong or short or ushort or byte or sbyte or decimal))
        {
            return false;
        }

        if (value is JsonElement element && element.TryGetInt64(out id)) return true;
        var raw = ToolArgs.GetString(arguments, key).AsSpan();
        return long.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out id) && HasIntegralDigits(raw);
    }

    private static bool HasIntegralDigits(ReadOnlySpan<char> raw)
    {
        // Check the entire significand: a parser with a fixed precision buffer can discard a nonzero tail.
        if (raw[0] == '-') raw = raw[1..];
        var exponentAt = raw.IndexOfAny('e', 'E');
        var exponent = 0;
        if (exponentAt >= 0)
        {
            var suffix = raw[(exponentAt + 1)..];
            if (!int.TryParse(suffix, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
            {
                // Only an all-zero significand can still be an Int64 with an unrepresentably large scale.
                return !raw[..exponentAt].ContainsAnyInRange('1', '9');
            }
            raw = raw[..exponentAt];
        }

        var point = raw.IndexOf('.');
        var scale = (point < 0 ? raw.Length : point) + (long)exponent;
        var digitCount = 0;
        foreach (var character in raw)
        {
            if (character == '.') continue;
            if (digitCount++ >= scale && character != '0') return false;
        }
        return true;
    }

    private static List<string>? Mentions(AIFunctionArguments arguments)
    {
        return arguments.TryGetValue("mentions", out var value) && ToolArgs.TryGetStringArray(value, out var items)
            ? [.. items]
            : null;
    }
}
