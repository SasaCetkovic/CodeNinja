using System.Text.Json;
using CodeNinja.Agents;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Cli;

public partial class Repl
{
    /// <summary>
    ///     A claude child's Claude Code hooks, as the relay calls them (<see cref="IClaudeRelayChild" />): they never wait
    ///     for <see cref="Gate" />, and answer at once, except <c>Stop</c> during a run, which waits for the run's decision.
    /// </summary>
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

        /// <summary>
        ///     A prompt was submitted: the idle time starts again. The prompt CodeNinja pasted gets, for the task, the join
        ///     block (when the chat held messages as the child joined) and the delivery block, and for a wake nothing; a prompt
        ///     the user typed is committed and gets the delivery block.
        /// </summary>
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

        /// <summary>
        ///     A <c>Bash</c> call: a <c>codeninja-chat</c> command is answered here and denied, so it never runs; any other
        ///     command runs, unless the type's <c>tools</c> leave out <c>Bash</c>.
        /// </summary>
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

        /// <summary>A tool call ended: a run counts it, and a run or a typed turn gets its unread chat messages.</summary>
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

        /// <summary>
        ///     A turn ended: during a run, its answer goes to the run, and the reply waits for the run's decision (a block, or
        ///     nothing); otherwise it ends a typed turn, whose answer is committed.
        /// </summary>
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
                // The end of a turn the user typed: the idle time starts again.
                Commit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, message)));
                ArmIdle();

                return null;
            }

            await using var waiting = cancellationToken.Register(() => stop.Reply.TrySetResult(null));

            return await stop.Reply.Task;
        }

        /// <summary>
        ///     A turn failed (such as on an API error), which Claude Code ends with <c>StopFailure</c> instead of <c>Stop</c>:
        ///     a run ends with <c>error: child failed: &lt;error&gt;: &lt;its last message&gt;</c>; a typed turn just ends.
        /// </summary>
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
