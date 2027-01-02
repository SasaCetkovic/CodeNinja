using System.Globalization;
using System.Net.Sockets;
using CodeNinja.Agents;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    internal const string ClaudeDidNotStart = "error: child failed: claude did not start";

    internal const string ClaudeDialogLeft = "answer Claude Code's dialog in its pane";

    private readonly ClaudeDialogPoint _claudeDialogPoint = new();

    // Guards the relay, its folder, the closings and whether the relay has stopped.
    private readonly Lock _interactiveLock = new();
    private readonly List<Task> _interactiveClosings = [];
    private readonly TimeProvider _interactiveTime;
    private bool _interactiveClaude;
    private InteractiveRelayServer? _interactiveRelay;
    private string? _interactiveRelayFolder;
    private bool _interactiveRelayStopped;

    private bool _interactiveAgy;
    private string? _agyPrintReason;
    private readonly AgyDialogPoint _agyDialogPoint = new();

    internal const string AgyWakePrompt = "You were mentioned in session chat. Within your task and permissions, answer directed questions publicly " +
                                          "using run_command with codeninja-chat post. Your private answer is not a chat post.";

    private HerdrCorePanes? _herdrCorePanes;
    internal IInteractivePanes? InteractivePanes => (IInteractivePanes?)_herdrPanes ?? (IInteractivePanes?)_herdrCorePanes ?? _tmuxPanes;

    private void DecideInteractiveRunners(bool interactiveRepl)
    {
        var enabled = _settings.Tmux?.Enabled == true || _settings.Herdr is { Enabled: not false, Panes: true };
        var blocker = InteractiveRunnerBlocker(interactiveRepl, enabled, InteractivePanes is not null, OperatingSystem.IsWindows());
        _interactiveClaude = Enabled(ExternalRunner.Claude, _settings.Agents?.Claude);
        _interactiveAgy = Enabled(ExternalRunner.Agy, _settings.Agents?.Agy);
        _agyPrintReason = _settings.Agents?.Agy?.EffectiveInteractive == true ? blocker : null;

        bool Enabled(string runner, InteractiveRunnerSettings? settings)
        {
            if (settings?.EffectiveInteractive != true)
            {
                return false;
            }

            if (blocker is null)
            {
                return true;
            }

            _logger.StartupNote($"agents.{runner}.interactive is on, but {blocker}, so {runner} sub-agents run in print mode");

            return false;
        }
    }

    internal static string? InteractiveRunnerBlocker(bool interactiveRepl, bool enabled, bool available, bool windows)
    {
        if (!interactiveRepl)
        {
            return "this is a one-shot run";
        }

        if (!enabled)
        {
            return "neither Herdr nor tmux panes are enabled";
        }

        if (!available)
        {
            return "no interactive pane backend is available";
        }

        return windows ? "CodeNinja runs on Windows" : null;
    }

    private async Task<string> RunInteractiveChildAsync(
        RunnerChild child,
        ChildCall call,
        AgentMode mode,
        string executable,
        CancellationToken cancellationToken)
    {
        // Agy assigns its own ID with the first PreInvocation hook.
        var claudeSessionId = child.Runner == ExternalRunner.Claude ? Guid.NewGuid().ToString("D") : null;
        var start = new ChildStart(
            Parent: Session,
            ParentStore: _store,
            ProfileOrRunner: child.Label,
            Profile: CurrentProfile,
            Parts: _prefixParts,
            RepoMap: null,
            History: [],
            Mode: mode,
            Call: call,
            ClaudeSessionId: claudeSessionId);

        var scope = BeginChild(start, cancellationToken);
        var chat = _chat;
        InteractiveChild? interactive = null;
        LiveChild? live = null;
        try
        {
            if (child.Resolution is { } resolution)
            {
                _logger.AgentResolved(resolution.ProfileName, child.Effort, resolution.ProfileSource, resolution.EffortSource);
            }

            _logger.AgentRunnerStarted(child.Runner, executable, mode.ToWire(), child.Model, child.Effort);
            var agent = scope.Spawn.Agent;
            var starting = $"started: {DisplayText.Safe(call.Description)} ({child.Started})";
            if (child.Runner == ExternalRunner.Agy)
            {
                starting += " · interactive · joining chat";
                LogChat("agyChannel", agent, null, "interactive · joining chat");
            }

            var label = new ChildRunLabel(call.Description, call.Prompt, starting, child.Label, scope.SpawnCallId);

            return await RunChildScopeAsync(scope, label, async () =>
            {
                if (StartInteractiveRelay() is { } relayError)
                {
                    return relayError;
                }

                interactive = new InteractiveChild(this, scope, agent, claudeSessionId, call.Description, child.Label, child.Started, mode, chat.Room,
                    InteractiveRequest(child, call, mode, executable, scope.Child.SessionId, agent));
                await interactive.Gate.WaitAsync(cancellationToken);
                if (await interactive.StartAsync(resume: false, cancellationToken) is { } startError)
                {
                    return startError;
                }

                RecordExternalUsage(scope.Child, child.Label, child.Runner);
                var started = interactive;
                live = JoinChat(chat, agent, call.Description, child.Label,
                    (member, messageId, operatorMentionId, token) => RunInteractiveWakeAsync(started, messageId, operatorMentionId, token),
                    () => ReleaseInteractiveChild(started));
                interactive.Joined(live.EarlierMessages);
                if (child.Runner == ExternalRunner.Agy)
                {
                    const string channel = "interactive · chat joined";
                    ChildStatus(scope.Child.SessionId, channel);
                    LogChat("agyChannel", agent, null, channel);
                }

                return await interactive.RunAsync(call.Prompt, cancellationToken);
            }, null, cancellationToken, feedPane: false);
        }
        finally
        {
            // The first run's log closes in the flow that began it; a started child lives on as a chat member.
            scope.CloseLog();
            if (live is null)
            {
                interactive?.Abandon();
                scope.Dispose();
            }
            else
            {
                interactive!.Gate.Release();
                EndAgentRun(chat, live);
                interactive.ArmIdle();
            }
        }
    }

    private ExternalRunRequest InteractiveRequest(RunnerChild child, ChildCall call, AgentMode mode, string executable, string childId, string agent)
    {
        var body = child.Type?.Body;
        var block = InteractiveChatPromptBlock(agent, agy: child.Runner == ExternalRunner.Agy);

        return new ExternalRunRequest(
            child.Runner,
            executable,
            call.Prompt,
            mode == AgentMode.Edit,
            _projectRoot,
            child.Model,
            child.Effort,
            string.IsNullOrWhiteSpace(body) ? block : body.Trim() + "\n\n" + block,
            Tools: child.Type?.Tools,
            SessionName: ExternalSessionName(childId, call.Description),
            AdditionalDirectories: SnapshotAdditionalDirectories());
    }

    internal static string InteractiveChatPromptBlock(string agent, bool agy = false)
    {
        var tool = agy ? "run_command" : "Bash";
        var guidance = agy
            ? "Form your own view from the evidence. Share a risk, missing check, conflicting assumption or simpler fix as soon as it could change someone's work. " +
              "Give evidence, consequence and next action; mention whoever needs to act. Answer directed questions in chat, even if it's 'no blocker found' with what you checked. " +
              "Skip greetings, status, agreement and repeated findings. Your final task answer goes to the parent separately.\n" +
              "The denial is intentional: [codeninja-chat ok] means success. If you see 'posted message #…', don't resend. [codeninja-chat error] explains what to fix.\n" +
              "Example: codeninja-chat post --mention agent-2 -- 'The key omits configuration. Release could get Debug output. Include configuration and test both.'\n"
            : "The normal prefix `PreToolUse:Bash hook error:` precedes the command's result.\n";

        return "# Session chat\n\n" +
               $"You are {agent}, a CodeNinja sub-agent sharing chat with main (your parent), agent-<n> (peers) and operator (the human). " +
               $"Use {tool}, one command per call. CodeNinja intercepts these commands without running a shell, even in plan mode and read-only work.\n" +
               guidance + "Use plain quoted text without backticks or $(...), even inside quotes. No chaining, pipes or redirection.\n" +
               $"- `codeninja-chat post [--mention <agent>]... [--request | --resolves <id>] [--] <text>` posts <text> as {agent}. " +
               "Each --mention names an agent to notify (main or agent-<n>) and may wake it when idle. Mention main for questions, not routine updates. " +
               "Use --request to open a nonblocking request for main (automatically mentioned). Close your own request by posting the outcome " +
               "with `--resolves <id>` or `--resolves=<id>` using its message ID. Quote the text and put -- before it if it starts with --.\n" +
               "- `codeninja-chat read [--after <id>] [--limit <n>] [--requests-only | --claims-offset <n>]` lists agents and messages after <id> " +
               "(0 for all), oldest first, with a file claims preview on the first page. The limit defaults to 50 (max 200). " +
               "Use --requests-only for open requests or --claims-offset for claims alone (zero-based offset, ignores --after). " +
               "Neither filter marks messages read.\n" +
               "- `codeninja-chat claim <path>` claims one project-relative file for coordination only; it grants no permissions. " +
               "Only its owner can `codeninja-chat release <path>` or `codeninja-chat transfer <path> <agent>`.\n" +
               "- Report a new actionable defect once with `codeninja-chat post --issue open -- 'evidence and impact'` instead of a duplicate broadcast. " +
               "Use `codeninja-chat read --issues open` (or `all`) or `codeninja-chat read --issue-id 12` for the opening ID. Within your task, take unassigned work with " +
               "`codeninja-chat post --issue assign --issue-id 12 --assignee self -- 'scope'`; wait for the receipt. Report your fix and checks or gaps with " +
               "`codeninja-chat post --issue ready --issue-id 12 -- 'evidence'`. Only main closes issues. Assignment grants no permissions and only explicit mentions can wake.\n" +
               "New chat messages also reach you with your tool results and prompts. ChatPost and ChatRead mean " +
               "`codeninja-chat post` and `codeninja-chat read`; after_id, requests_only=true and claims_offset mean `--after`, `--requests-only` and `--claims-offset`.";
    }

    private string? StartInteractiveRelay()
    {
        lock (_interactiveLock)
        {
            if (_interactiveRelay is not null)
            {
                return null;
            }

            if (_interactiveRelayStopped)
            {
                return "error: child failed: the session is ending";
            }

            string? folder = null;
            try
            {
                folder = PrivateRuntimeFolder.Create();
                _interactiveRelay = InteractiveRelayServer.Start(folder);
                _interactiveRelayFolder = folder;

                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SocketException or PlatformNotSupportedException or ArgumentException)
            {
                if (folder is not null)
                {
                    PrivateRuntimeFolder.TryDelete(folder);
                }

                return "error: child failed: cannot start the interactive relay: " + DisplayText.OneLine(ex.Message);
            }
        }
    }

    private void UnregisterInteractiveChild(string token)
    {
        lock (_interactiveLock)
        {
            _interactiveRelay?.Unregister(token);
        }
    }

    private InteractiveRelayServer InteractiveRelay
    {
        get
        {
            lock (_interactiveLock)
            {
                return _interactiveRelay ?? throw new InvalidOperationException("The interactive relay is not running.");
            }
        }
    }

    // An idle timeout can close the pane while the child is still a member of the chat.
    private async Task RunInteractiveWakeAsync(InteractiveChild interactive, long messageId, long? operatorMentionId, CancellationToken cancellationToken)
    {
        var scope = interactive.Scope;
        using var rootScope = _logger.BeginScope(_logContext);
        _logger.ChatEvent("wake", interactive.AgentId, messageId, null);
        try
        {
            await WaitForPromptReadAsync(cancellationToken);
            await interactive.Gate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            scope.ResetRun();
            if (interactive.SkipWake(messageId, operatorMentionId) is not null)
            {
                return;
            }

            using var logContext = SessionLogContext.Bound(_sessionFolder, scope.Child.SessionId);
            using var logScope = _logger.BeginScope(logContext);
            var label = new ChildRunLabel(
                interactive.Description,
                interactive.WakeText,
                string.Create(CultureInfo.InvariantCulture, $"woken by chat message #{messageId} ({interactive.Started})"),
                interactive.JsonLabel,
                ParentCallId: null,
                WokenBy: messageId);

            await RunChildScopeAsync(scope, label, async () =>
            {
                var answer = await interactive.RunAsync(interactive.WakeText, cancellationToken, messageId, operatorMentionId);
                if (operatorMentionId is { } replyTo && scope.Outcome == "completed" && !interactive.Room.Chat.HasPostedAfter(interactive.AgentId, replyTo))
                {
                    PostFallbackChildReply(interactive.Room, interactive.AgentId, replyTo, answer);
                }

                return answer;
            }, null, cancellationToken, feedPane: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Canceled with its session or by Ctrl+C; its finish line says so.
        }
        finally
        {
            interactive.Gate.Release();
            interactive.ArmIdle();
        }
    }

    private void ReleaseInteractiveChild(InteractiveChild interactive)
    {
        lock (_interactiveLock)
        {
            Task closing;
            using (ExecutionContext.SuppressFlow())
            {
                closing = Task.Run(interactive.CloseAsync);
            }

            _interactiveClosings.Add(closing);
        }
    }

    private async Task StopInteractiveRelayAsync()
    {
        Task[] closings;
        lock (_interactiveLock)
        {
            _interactiveRelayStopped = true;
            closings = [.. _interactiveClosings];
        }

        // The closings release their children's tokens, so the relay stops after them.
        await Task.WhenAll(closings);
        InteractiveRelayServer? relay;
        string? folder;
        lock (_interactiveLock)
        {
            relay = _interactiveRelay;
            folder = _interactiveRelayFolder;
            _interactiveRelay = null;
            _interactiveRelayFolder = null;
        }

        if (relay is not null)
        {
            await relay.DisposeAsync();
        }

        if (folder is not null)
        {
            PrivateRuntimeFolder.TryDelete(folder);
        }
    }

    private enum InteractivePaste
    {
        Task,
        Wake
    }
}
