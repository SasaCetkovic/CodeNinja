using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    private sealed partial class ClaudeChild
    {
        public Task<string?> SessionStartAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _started.TrySetResult();
            }

            return Task.FromResult<string?>(null);
        }

        // RunAsync already committed pasted prompts. Only text typed directly in the pane needs a transcript entry.
        public Task<string?> UserPromptSubmitAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            ClaudePaste? kind;
            int earlier;
            lock (_lock)
            {
                if (_released)
                {
                    return Task.FromResult<string?>(null);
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
            if (kind == ClaudePaste.Wake)
            {
                return Task.FromResult<string?>(null);
            }

            if (kind is null)
            {
                Commit(new UserExchangeUnit(new ChatMessage(ChatRole.User, ClaudeRelayProtocol.StringProperty(hook, "prompt") ?? string.Empty)));
            }

            var join = kind == ClaudePaste.Task && earlier > 0 ? SessionChat.JoinBlock(AgentId, Room.RosterLine(AgentId), earlier) : null;
            var delivery = Room.TakeDeliveryBlock(AgentId);
            var context = join is null ? delivery : delivery is null ? join : join + "\n" + delivery;

            return Task.FromResult(context is null ? null : ClaudeRelayProtocol.AdditionalContext("UserPromptSubmit", context));
        }

        // Deny the shell call even on success: the relay already handled the chat command.
        public Task<string?> PreToolUseAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            if (ClaudeRelayProtocol.StringProperty(hook, "tool_name") != "Bash")
            {
                return Task.FromResult<string?>(null);
            }

            var command = hook.TryGetProperty("tool_input", out var input) ? ClaudeRelayProtocol.StringProperty(input, "command") : null;
            if (ClaudeChatCommand.IsChatCommand(command))
            {
                return Task.FromResult<string?>(ClaudeRelayProtocol.Deny(ClaudeChatCommand.Run(Room, AgentId, command!)));
            }

            return Task.FromResult(ExternalRunner.LeavesOutBash(_request.Tools) ? ClaudeRelayProtocol.Deny(ClaudeRelayCommand.NoShellReason) : null);
        }

        public Task<string?> PostToolUseAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            bool running;
            lock (_lock)
            {
                if (_released || (_run is null && !_typedTurn))
                {
                    return Task.FromResult<string?>(null);
                }

                running = _run is not null;
            }

            if (running)
            {
                _repl.CountChildCall(Scope);
            }

            var delivery = Room.TakeDeliveryBlock(AgentId);

            return Task.FromResult(delivery is null ? null : ClaudeRelayProtocol.AdditionalContext("PostToolUse", delivery));
        }

        // The run's SubagentStop hooks can still block completion, so wait for their decision before replying.
        public async Task<string?> StopAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            var message = ClaudeRelayProtocol.StringProperty(hook, "last_assistant_message") ?? string.Empty;
            var stop = new ClaudeStop(message);
            lock (_lock)
            {
                _typedTurn = false;
                if (_released)
                {
                    return null;
                }

                if (_run is null || !_run.Stops.Writer.TryWrite(stop))
                {
                    stop = null;
                }
            }

            if (stop is null)
            {
                Commit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, message)));
                ArmIdle();

                return null;
            }

            await using var waiting = cancellationToken.Register(() => stop.Reply.TrySetResult(null));

            return await stop.Reply.Task;
        }

        // Claude Code sends StopFailure instead of Stop on errors, so the run would otherwise wait indefinitely.
        public Task<string?> StopFailureAsync(JsonElement hook, CancellationToken cancellationToken)
        {
            var error = ClaudeRelayProtocol.StringProperty(hook, "error");
            var message = ClaudeRelayProtocol.StringProperty(hook, "last_assistant_message");
            var failure = DisplayText.OneLine(string.Join(": ", new[] { "claude", error, message }.Where(part => !string.IsNullOrWhiteSpace(part))));
            bool typed;
            lock (_lock)
            {
                _typedTurn = false;
                typed = _run is null;
                if (!_released)
                {
                    // Nothing waits for its reply: the turn has ended.
                    _run?.Stops.Writer.TryWrite(ClaudeStop.TurnFailed(failure));
                }
            }

            if (typed)
            {
                ArmIdle();
            }

            return Task.FromResult<string?>(null);
        }
    }
}
