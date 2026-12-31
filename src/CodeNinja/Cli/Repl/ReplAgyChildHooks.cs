using System.Text.Json;
using static CodeNinja.Cli.InteractiveRelayProtocol;

namespace CodeNinja.Cli;

public partial class Repl
{
    private sealed partial class InteractiveChild
    {
        private string? _agyFolder;
        private string? _agyConversation;
        private TaskCompletionSource<string?>? _agySubmission;
        private int? _agyFirstStep;

        private async Task<string?> AnswerAgyAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            var conversation = StringProperty(hook, "conversationId");
            // Workspace hooks are inherited by Agy's own subagents. They must not claim this turn or chat identity.
            if (conversation is null || !Guid.TryParseExact(conversation, "D", out _) || StringProperty(hook, "rootConversationId") != conversation)
            {
                return null;
            }

            var name = StringProperty(hook, "hookEventName");
            lock (_lock)
            {
                if (_released || (_agyConversation is null ? name != "PreInvocation" : _agyConversation != conversation))
                {
                    return null;
                }

                _agyConversation = conversation;
            }

            switch (name)
            {
                case "PreInvocation":
                    return await BeforeAgyInvocationAsync(hook, cancellationToken);
                case "PreToolUse":
                    var command = AgyHooks.Command(hook);
                    if (InteractiveChatCommand.IsChatCommand(command))
                    {
                        // Agy skips PostToolUse for denied commands, including chat handled by the relay.
                        RecordToolUse();
                        return AgyHooks.Decision("deny", InteractiveChatCommand.Run(Room, AgentId, command!));
                    }

                    break;
                case "PostToolUse":
                    // PreInvocation delivers unread chat before the next model call, without replacing the tool result.
                    RecordToolUse();
                    break;
                case "Stop":
                    return await AgyStoppedAsync(hook, conversation, cancellationToken);
            }

            return "{}";
        }

        private async Task<string> BeforeAgyInvocationAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            Task<string?>? submission;
            lock (_lock)
            {
                // SessionStart doesn't fire on --conversation. PreInvocation runs on both new and resumed turns.
                submission = _agySubmission?.Task;
                if (submission is not null)
                {
                    _started.TrySetResult();
                }
            }

            var context = submission is null ? null : await submission.WaitAsync(cancellationToken);
            var first = hook.TryGetProperty("invocationNum", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var n) && n == 0;
            bool submitting;
            lock (_lock)
            {
                submitting = first && (_pending is not null || _run is null && !_typedTurn);
                if (_released || Pane is null || (!submitting && _run is null && !_typedTurn))
                {
                    return "{}";
                }

                // Reserve the manual turn before a chat wake can install a pending prompt.
                if (submitting && _pending is null)
                {
                    _typedTurn = true;
                }

                // Agy increments invocationNum across a Stop continuation but starts a fresh range of steps.
                if (first || _agyFirstStep is null)
                {
                    _agyFirstStep = hook.TryGetProperty("initialNumSteps", out var step) && step.ValueKind == JsonValueKind.Number && step.TryGetInt32(out var index) && index >= 0 ? index : null;
                }
            }

            var delivery = submitting ? SubmitPrompt(StringProperty(hook, "lastUserInput")) : Room.TakeDeliveryBlock(AgentId);
            if (delivery is not null)
            {
                context = context is null ? delivery : context + "\n\n" + delivery;
            }

            return string.IsNullOrEmpty(context) ? "{}" : AgyHooks.Context(context);
        }

        private async Task<string> AgyStoppedAsync(JsonElement hook, string conversation, CancellationToken cancellationToken)
        {
            int? first;
            lock (_lock)
            {
                first = _agyFirstStep;
                _agyFirstStep = null;
            }

            var reason = StringProperty(hook, "terminationReason");
            var error = StringProperty(hook, "error");
            if (!string.IsNullOrWhiteSpace(error) || reason is not ("NO_TOOL_CALL" or "TERMINAL_STEP_TYPE" or "INJECTED_RESPONSE"))
            {
                FailTurn("agy: " + DisplayText.OneLine(string.IsNullOrWhiteSpace(error) ? reason ?? "unknown stop reason" : error));

                return "{}";
            }

            try
            {
                if (first is not null && AgyHooks.ReadAnswer(StringProperty(hook, "transcriptPath"), conversation, first.Value) is { Length: > 0 } answer)
                {
                    return await CompleteTurnAsync(answer, cancellationToken) ?? "{}";
                }

                FailTurn("agy: no final answer in the turn transcript");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                FailTurn("agy: cannot read the turn transcript: " + DisplayText.OneLine(ex.Message));
            }

            return "{}";
        }
    }
}
