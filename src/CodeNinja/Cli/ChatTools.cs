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
        "ChatRead lists the agents. Mention main for questions, not routine updates. Sub-agents: use RequestInput instead if you need an answer before continuing.";

    private const string _ReadDescription =
        "Read the session chat, which every agent of this session shares: main (the root agent), agent-<n> (each sub-agent) and operator (the human). " +
        "Returns the agents with their running or idle state, then the messages after after_id, oldest first, at most limit. " +
        "Unread messages also arrive with your next tool result or message. Mentions in ChatPost wake an idle agent, but only a limited number of runs between the operator's inputs; " +
        "main is never woken in a one-shot run.";

    private const string _PostSchema = """
                                       {"type":"object","properties":{
                                         "text":{"type":"string","description":"The message."},
                                         "mentions":{"type":"array","items":{"type":"string"},"description":"Agents to notify: main or agent-<n>."}
                                       },"required":["text"],"additionalProperties":false}
                                       """;

    private const string _ReadSchema = """
                                       {"type":"object","properties":{
                                         "after_id":{"type":"integer","minimum":0,"description":"Return the messages with a higher id; 0 for all."},
                                         "limit":{"type":"integer","minimum":1,"maximum":200,"description":"The most messages to return; 50 when omitted."}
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

                return Task.FromResult(current.Post(agent, ToolArgs.GetString(arguments, "text") ?? string.Empty, Mentions(arguments)));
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

                var afterId = Math.Max(0, ToolArgs.GetInt(arguments, "after_id") ?? 0);
                var limit = Math.Clamp(ToolArgs.GetInt(arguments, "limit") ?? DefaultReadLimit, 1, 200);

                return Task.FromResult(current.Read(agent, afterId, limit));
            });
    }

    private static List<string>? Mentions(AIFunctionArguments arguments)
    {
        return arguments.TryGetValue("mentions", out var value) && ToolArgs.TryGetStringArray(value, out var items)
            ? [.. items]
            : null;
    }
}
