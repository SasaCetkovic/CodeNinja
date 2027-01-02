using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    private sealed partial class InteractiveChild
    {
        // Core can wait for a human draft between reserving a wake and actually submitting it.
        // Until its own prompt hook arrives, neither a tool call nor a Stop belongs to that wake.
        private InteractiveRun? HookRun => _run is { CorePaste: true } && (_typedTurn || _pending is not null) ? null : _run;

        private bool OwnsCoreTurn(InteractiveRun run)
        {
            // _typedTurn alone can't distinguish an idle terminal from an unsent human draft.
            // SubmitPrompt clears _pending only for the matching automatic submission.
            lock (_lock) return !_released && _run == run && _pending is null && !_typedTurn && !run.Stops.Reader.TryPeek(out _);
        }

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
                if (_run is { CorePaste: true } run)
                {
                    // The TUI may strip surrounding whitespace (including our protective space
                    // before / or !) and normalize line endings, but never match just a prefix.
                    var text = run.SubmittedText;
                    var match = kind is not null && text is not null && prompt?.Trim().ReplaceLineEndings("\n") == text.Trim().ReplaceLineEndings("\n");
                    if (kind is null || (match && _typedTurn))
                    {
                        // Both prompts are already in flight; no reliable way to attribute the Stop.
                        run.Stops.Writer.TryWrite(InteractiveStop.TurnFailed("a manual turn overlapped the submitted prompt"));
                    }
                    if (!match || _typedTurn) kind = null;
                    else Scope.Child.CommitUserMessage(new ChatMessage(ChatRole.User, text));
                }
                earlier = _earlierMessages;
                if (kind is null)
                {
                    _typedTurn = true;
                    Scope.Child.CommitUserMessage(new ChatMessage(ChatRole.User, prompt ?? string.Empty));
                }
                else
                {
                    _pending = null;
                }
            }

            ArmIdle();
            if (kind == InteractivePaste.Wake)
            {
                return null;
            }

            return kind == InteractivePaste.Task
                ? Room.TakeInitialDeliveryBlock(AgentId, earlier)
                : Room.TakeDeliveryBlock(AgentId);
        }

        private bool RecordToolUse()
        {
            bool running;
            lock (_lock)
            {
                running = HookRun is not null;
                if (_released || (!running && !_typedTurn))
                {
                    return false;
                }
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

                if (HookRun is not { } run || !run.Stops.Writer.TryWrite(stop))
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
                var run = HookRun;
                _typedTurn = false;
                typed = run is null;
                if (!_released)
                {
                    // Nothing waits for its reply: the turn has ended.
                    run?.Stops.Writer.TryWrite(InteractiveStop.TurnFailed(failure));
                }
            }

            if (typed)
            {
                ArmIdle();
            }
        }
    }
}
