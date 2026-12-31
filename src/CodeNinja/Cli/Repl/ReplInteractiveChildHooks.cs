using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    private sealed partial class InteractiveChild
    {
        // RunAsync already committed pasted prompts. Only text typed directly in the pane needs a transcript entry.
        private string? SubmitPrompt(string? prompt)
        {
            InteractivePaste? kind;
            int earlier;
            lock (_lock)
            {
                if (_released)
                {
                    return null;
                }

                kind = _pending;
                _pending = null;
                earlier = _earlierMessages;
                if (kind is null)
                {
                    _typedTurn = true;
                }
            }

            ArmIdle();
            if (kind == InteractivePaste.Wake)
            {
                return null;
            }

            if (kind is null)
            {
                Commit(new UserExchangeUnit(new ChatMessage(ChatRole.User, prompt ?? string.Empty)));
            }

            var join = kind == InteractivePaste.Task && earlier > 0 ? SessionChat.JoinBlock(AgentId, Room.RosterLine(AgentId), earlier) : null;
            var delivery = Room.TakeDeliveryBlock(AgentId);

            return join is null ? delivery : delivery is null ? join : join + "\n" + delivery;
        }

        private bool RecordToolUse()
        {
            bool running;
            lock (_lock)
            {
                if (_released || (_run is null && !_typedTurn))
                {
                    return false;
                }

                running = _run is not null;
            }

            if (running)
            {
                _repl.CountChildCall(Scope);
            }

            return true;
        }

        // The run's SubagentStop hooks can still block completion, so wait for their decision before replying.
        private async Task<string?> CompleteTurnAsync(string message, CancellationToken cancellationToken)
        {
            var stop = new InteractiveStop(message);
            lock (_lock)
            {
                if (_released)
                {
                    return null;
                }

                if (_run is null || !_run.Stops.Writer.TryWrite(stop))
                {
                    // Finish the typed exchange before a waiting wake can append its prompt.
                    Scope.Child.CommitUnit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, message)));
                    stop = null;
                }

                _typedTurn = false;
            }

            if (stop is null)
            {
                ArmIdle();

                return null;
            }

            await using var waiting = cancellationToken.Register(() => stop.Reply.TrySetResult(null));

            return await stop.Reply.Task;
        }

        private void FailTurn(string failure)
        {
            bool typed;
            lock (_lock)
            {
                _typedTurn = false;
                typed = _run is null;
                if (!_released)
                {
                    // Nothing waits for its reply: the turn has ended.
                    _run?.Stops.Writer.TryWrite(InteractiveStop.TurnFailed(failure));
                }
            }

            if (typed)
            {
                ArmIdle();
            }
        }
    }
}
