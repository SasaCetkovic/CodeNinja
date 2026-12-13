using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     <c>main</c>'s ephemeral side replies to operator chat messages (<c>@main</c> or messages with no <c>@mention</c>):
///     each runs on a fork of <c>main</c>'s stable prefix and committed history (<see cref="ForkHistory" />) with
///     <c>tool_choice: none</c>, serialized one at a time with sub-agent question forks (<see cref="_questionForks" />).
///     Nothing of it runs hooks or tools, writes to <c>main</c>'s terminal, commits to <c>main</c>'s transcript or session
///     file, or moves <c>main</c>'s context meter. The reply is posted directly to the session chat as <c>main</c>.
/// </summary>
public partial class Repl
{
    /// <summary>
    ///     Answers one operator chat <paramref name="message" /> on <paramref name="state" /> via an ephemeral fork of
    ///     <c>main</c>, posting the reply to the session chat as <c>main</c>. A failed or empty reply writes a notice line to
    ///     the chat pane and logs a <c>forkReply</c> diagnostic.
    /// </summary>
    private async Task AnswerOperatorInChatAsync(ChatState state, SessionChatMessage message, CancellationToken cancellationToken)
    {
        string? reply = null;
        string? failure = null;
        try
        {
            await EnsureLoadedAsync(cancellationToken);
            await _questionForks.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (state.Room.Chat.IsClosed)
                {
                    return;
                }

                var history = state.Room.Chat.RecentThrough(message.Id, ChatFork.MaxHistoryMessages);
                var roster = ChatRoom.WithRecordNote(state.Room.RosterLine(SessionChat.MainAgent), history);
                var messages = ForkHistory();
                messages.Add(new ChatMessage(ChatRole.User, ChatFork.Prompt(roster, history, message)));
                reply = await SendMainChatForkAsync(messages, JsonLines, cancellationToken);
            }
            finally
            {
                _questionForks.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            failure = DisplayText.OneLine($"{ex.GetType().Name}: {ex.Message}");
        }

        if (cancellationToken.IsCancellationRequested || state.Room.Chat.IsClosed)
        {
            return;
        }

        if (failure is not null)
        {
            LogChat("forkReply", SessionChat.MainAgent, message.Id, failure);
            WriteFeedLine(state, ChatFork.NoReplyLine());

            return;
        }

        var text = ChatFork.FitMessage(reply, ChatLimits.EffectiveMaxMessageChars);
        if (text.Length == 0)
        {
            LogChat("forkReply", SessionChat.MainAgent, message.Id, "empty reply");
            WriteFeedLine(state, ChatFork.NoReplyLine());

            return;
        }

        var posted = state.Room.Chat.Post(SessionChat.MainAgent, text, mentions: null);
        if (posted.Message is not null)
        {
            LogChat("forkReply", SessionChat.MainAgent, message.Id, null);

            return;
        }

        if (state.Room.Chat.IsClosed)
        {
            return;
        }

        if (posted.WriteFailed)
        {
            LogChat("writeFailed", SessionChat.MainAgent, message.Id, posted.Error);
        }

        LogChat("forkReply", SessionChat.MainAgent, message.Id, posted.Error);
        WriteFeedLine(state, ChatFork.NoReplyLine(StripErrorPrefix(posted.Error)));
    }

    /// <summary>
    ///     Sends a chat side-fork request with <c>main</c>'s tools and <c>tool_choice: none</c>, through the
    ///     provider-diagnostics decorator over <c>main</c>'s raw provider, logged in <c>main</c>'s session log and with
    ///     jsonl <c>usage</c> attributed to <c>main</c> (<c>agentId: null</c>). Not disposed: disposing it would dispose
    ///     <c>main</c>'s provider.
    /// </summary>
    private async Task<string> SendMainChatForkAsync(List<ChatMessage> messages, JsonLinesOutput? jsonLines, CancellationToken cancellationToken)
    {
        using var scope = _logger.BeginScope(_logContext);
        var options = new ChatOptions { Tools = Tools.ToList(), ToolMode = ChatToolMode.None };
        var client = _providerPipelines.Diagnostics(_provider, jsonLines == null ? null : record => jsonLines.Usage(record, null));
        var response = await client.GetResponseAsync(messages, options, cancellationToken);

        return response.Text;
    }

    private static string? StripErrorPrefix(string? error)
    {
        if (error is null)
        {
            return null;
        }

        const string prefix = "error: ";

        return error.StartsWith(prefix, StringComparison.Ordinal) ? error[prefix.Length..] : error;
    }
}
