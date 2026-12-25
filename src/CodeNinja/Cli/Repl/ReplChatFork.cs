using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    // Operator chat replies must not run tools or hooks, change main's transcript or count toward its context meter.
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

    // Disposing the diagnostics wrapper would also dispose main's provider.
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
