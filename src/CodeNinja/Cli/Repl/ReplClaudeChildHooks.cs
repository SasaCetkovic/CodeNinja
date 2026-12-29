using System.Text.Json;
using CodeNinja.Agents;

namespace CodeNinja.Cli;

public partial class Repl
{
    private sealed partial class InteractiveChild
    {
        public Task<string?> SessionStartAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _started.TrySetResult();
            }

            return Task.FromResult<string?>(null);
        }

        public Task<string?> UserPromptSubmitAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            var context = SubmitPrompt(InteractiveRelayProtocol.StringProperty(hook, "prompt"));

            return Task.FromResult(context is null ? null : InteractiveRelayProtocol.AdditionalContext("UserPromptSubmit", context));
        }

        // Deny the shell call even on success: the relay already handled the chat command.
        public Task<string?> PreToolUseAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            if (InteractiveRelayProtocol.StringProperty(hook, "tool_name") != "Bash")
            {
                return Task.FromResult<string?>(null);
            }

            var command = hook.TryGetProperty("tool_input", out var input) ? InteractiveRelayProtocol.StringProperty(input, "command") : null;
            if (InteractiveChatCommand.IsChatCommand(command))
            {
                return Task.FromResult<string?>(InteractiveRelayProtocol.Deny(InteractiveChatCommand.Run(Room, AgentId, command!)));
            }

            return Task.FromResult(ExternalRunner.LeavesOutBash(_request.Tools) ? InteractiveRelayProtocol.Deny(InteractiveRelayCommand.NoShellReason) : null);
        }

        public Task<string?> PostToolUseAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            var delivery = RecordToolUse() ? Room.TakeDeliveryBlock(AgentId) : null;

            return Task.FromResult(delivery is null ? null : InteractiveRelayProtocol.AdditionalContext("PostToolUse", delivery));
        }

        public Task<string?> StopAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            return CompleteTurnAsync(InteractiveRelayProtocol.StringProperty(hook, "last_assistant_message") ?? string.Empty, cancellationToken);
        }

        // Claude Code sends StopFailure instead of Stop on errors.
        public Task<string?> StopFailureAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            var error = InteractiveRelayProtocol.StringProperty(hook, "error");
            var message = InteractiveRelayProtocol.StringProperty(hook, "last_assistant_message");
            FailTurn(DisplayText.OneLine(string.Join(": ", new[] { "claude", error, message }.Where(part => !string.IsNullOrWhiteSpace(part)))));

            return Task.FromResult<string?>(null);
        }
    }
}
