using System.Globalization;
using System.Text.Json;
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
        "Main: report final verification with integration and supporting text. For advisory file ownership, use file_action instead of posting a message.";

    private const string _ReadDescription =
        "Read the session chat, which every agent of this session shares: main (the root agent), agent-<n> (each sub-agent) and operator (the human). " +
        "Returns the roster, open requests and messages after after_id, oldest first, at most limit. The first page previews active file claims; use claims_offset to page them separately. " +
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
                                         "to":{"type":"string","description":"New owner from the roster, required for transfer only."}
                                       },"additionalProperties":false}
                                       """;

    private const string _ReadSchema = """
                                       {"type":"object","properties":{
                                         "requests_only":{"type":"boolean","description":"Only unresolved requests for main, even if already read. Does not advance the chat cursor."},
                                         "claims_offset":{"type":"integer","minimum":0,"maximum":2147483647,"description":"Return only active file claims in path order, starting at this zero-based offset. Ignores after_id, does not advance the chat cursor and cannot be combined with requests_only=true."},
                                         "after_id":{"type":"integer","minimum":0,"description":"Return the messages with a higher id; 0 for all."},
                                         "limit":{"type":"integer","minimum":1,"maximum":200,"description":"The most messages or claims to return; 50 when omitted."}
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

                int? claimsOffset = null;
                if (arguments.ContainsKey("claims_offset"))
                {
                    if (!int.TryParse(ToolArgs.GetString(arguments, "claims_offset"), NumberStyles.Float, CultureInfo.InvariantCulture, out var offset))
                    {
                        return Task.FromResult("error: claims_offset must be a non-negative integer");
                    }

                    claimsOffset = offset;
                }

                var afterId = Math.Max(0, ToolArgs.GetInt(arguments, "after_id") ?? 0);
                var limit = Math.Clamp(ToolArgs.GetInt(arguments, "limit") ?? DefaultReadLimit, 1, 200);

                return Task.FromResult(current.Read(agent, afterId, limit, ToolArgs.GetBool(arguments, "requests_only") == true, claimsOffset));
            });
    }

    internal static bool IsFileAction(AIFunctionArguments arguments) =>
        arguments.ContainsKey("file_action") || arguments.ContainsKey("path") || arguments.ContainsKey("to");

    private static string Post(ChatRoom room, string agent, AIFunctionArguments arguments)
    {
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

    private static List<string>? Mentions(AIFunctionArguments arguments)
    {
        return arguments.TryGetValue("mentions", out var value) && ToolArgs.TryGetStringArray(value, out var items)
            ? [.. items]
            : null;
    }
}
