using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    // The main turn cannot call ChatPost until its whole Agent batch returns. A fork can answer in the meantime.
    private async Task AnswerInChatAsync(ChatState state, IReadOnlyList<SessionChatMessage> targets, CancellationToken cancellationToken)
    {
        var message = targets[^1];
        var fromAgent = message.Sender != SessionChat.OperatorSender;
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

                if (fromAgent)
                {
                    targets = targets.Where(m => state.IsDelegatingTo(m.Sender)).OrderBy(m => m.Id).ToArray();
                    if (targets.Count == 0 || !state.Room.Scheduler.TryTakeRootFork())
                    {
                        return;
                    }

                    message = targets[^1];
                }

                // Include intervening answers, but not operator questions waiting for their own fork.
                var through = fromAgent ? state.Room.Chat.LastId : message.Id;
                var history = state.Room.Chat.RecentThrough(through, ChatFork.MaxHistoryMessages)
                    .Where(m => m.Id <= message.Id || m.Sender != SessionChat.OperatorSender).ToArray();
                var roster = ChatRoom.WithRecordNote(state.Room.RosterLine(SessionChat.MainAgent), history);
                var messages = ForkHistory();
                var prompt = fromAgent ? ChatFork.AgentPrompt(roster, history, targets) : ChatFork.Prompt(roster, history, message);
                messages.Add(new ChatMessage(ChatRole.User, prompt));
                using var scope = _logger.BeginScope(_logContext);
                reply = await SendForkAsync(null, messages, JsonLines, cancellationToken);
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
            failure = DisplayText.OneLine($"{ex.GetType().Name}: {ContextOverflow.FailureMessage(ex)}");
        }

        if (cancellationToken.IsCancellationRequested || state.Room.Chat.IsClosed)
        {
            return;
        }

        if (fromAgent && reply?.Trim() == ChatFork.NoReply)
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

        // No automatic mentions: the running children will receive this with their next result.
        if (state.PostForkReply(text, cancellationToken) is not { } posted)
        {
            return;
        }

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
