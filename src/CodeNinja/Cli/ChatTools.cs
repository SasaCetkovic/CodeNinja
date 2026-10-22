using System.Text.Json;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

/// <summary>
///     The session chat's two tools, <c>ChatPost</c> and <c>ChatRead</c>: fixed names, schemas and descriptions (no setting
///     and no roster in them, so the <c>tools</c> part stays byte-stable), <c>read</c> access so every mode may use them,
///     and each instance bound to one agent, which is the sender of its posts; no argument names a sender. An agent type
///     whose <c>tools</c> list leaves them out has them blocked by its gate as usual.
/// </summary>
internal static class ChatTools
{
    public const string PostName = "ChatPost";
    public const string ReadName = "ChatRead";

    /// <summary>The <c>ChatRead</c> page size when <c>limit</c> is not given.</summary>
    public const int DefaultReadLimit = 50;

    private const string _PostDescription =
        "Post a message to the session chat, which every agent of this session shares: main (the root agent), agent-<n> (each sub-agent, n as in its id) and operator (the human). " +
        "Name agents in mentions (main or agent-<n>, a leading @ is fine; operator cannot be mentioned) to wake one that is idle; a running agent is never interrupted. " +
        "A post is stored, not delivered at once: each agent gets the messages it has not read with its next tool result or message. " +
        "Mentions wake only a limited number of runs between the operator's inputs; a mention over the limit wakes no one, and its message waits unread. " +
        "main is never woken in a one-shot run: it reads new messages with its next tool result. " +
        "ChatRead lists the agents.";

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

    /// <summary>Whether <paramref name="name" /> is one of the chat tools.</summary>
    public static bool IsChatTool(string name)
    {
        return name is PostName or ReadName;
    }

    /// <summary>
    ///     <c>ChatPost</c> for <paramref name="agent" /> in the chat <paramref name="room" /> returns, read at each call; no
    ///     room is a closed chat.
    /// </summary>
    public static ToolFunction Post(string agent, Func<ChatRoom?> room)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);
        ArgumentNullException.ThrowIfNull(room);

        return new ToolFunction(
            PostName,
            _PostDescription,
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

    /// <summary><c>ChatRead</c> for <paramref name="agent" /> in the chat <paramref name="room" /> returns, read at each call.</summary>
    public static ToolFunction Read(string agent, Func<ChatRoom?> room)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agent);
        ArgumentNullException.ThrowIfNull(room);

        return new ToolFunction(
            ReadName,
            _ReadDescription,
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

    /// <summary>The call's <c>mentions</c>: none when absent; the schema has checked it is an array of strings.</summary>
    private static List<string>? Mentions(AIFunctionArguments arguments)
    {
        if (!arguments.TryGetValue("mentions", out var value) || value is null)
        {
            return null;
        }

        var element = JsonFreeForm.ToElement(value);

        return element.ValueKind == JsonValueKind.Array
            ? element.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToList()
            : null;
    }
}
