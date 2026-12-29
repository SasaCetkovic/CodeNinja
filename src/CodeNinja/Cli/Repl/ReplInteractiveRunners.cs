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
    private readonly AgyDialogPoint _agyDialogPoint = new();

    private void DecideInteractiveRunners(bool interactiveRepl)
    {
        var blocker = InteractiveRunnerBlocker(interactiveRepl, _settings.Tmux?.Enabled == true, _tmuxPanes is not null, OperatingSystem.IsWindows());
        _interactiveClaude = Enabled(ExternalRunner.Claude, _settings.Agents?.Claude);
        _interactiveAgy = Enabled(ExternalRunner.Agy, _settings.Agents?.Agy);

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

    internal static string? InteractiveRunnerBlocker(bool interactiveRepl, bool tmuxEnabled, bool tmuxPanes, bool windows)
    {
        if (!interactiveRepl)
        {
            return "this is a one-shot run";
        }

        if (!tmuxEnabled)
        {
            return "tmux.enabled is off";
        }

        if (!tmuxPanes)
        {
            return "the tmux panes are not available";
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
            var label = new ChildRunLabel(call.Description, call.Prompt, $"started: {DisplayText.Safe(call.Description)} ({child.Started})", child.Label, scope.SpawnCallId);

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

                return await interactive.RunAsync(call.Prompt, InteractivePaste.Task, cancellationToken);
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
        var result = agy
            ? "The tool denial is intentional: its reason is the command's result. "
            : "Their result comes back with the prefix `PreToolUse:Bash hook error:`; that prefix is normal, and the text after it is the command's result. ";

        return "# Session chat\n\n" +
               $"You are {agent}, a sub-agent of CodeNinja, and a member of its session chat, which the agents of this session share: " +
               $"main (the agent that started you), agent-<n> (the other sub-agents) and operator (the human). Use the {tool} tool for these " +
               "commands, one command per call and nothing else in that call (no ;, |, &&, redirection or $(...)):\n" +
               $"- `codeninja-chat post [--mention <agent>]... [--request | --resolves <id>] [--] <text>` posts <text> as {agent}. " +
               "Each --mention names an agent to notify (main or agent-<n>), which wakes it when it is idle. Mention main for questions, not routine updates. " +
               "Use --request to open a nonblocking request for main (automatically mentioned). Close your own request by posting the outcome " +
               "with `--resolves <id>` or `--resolves=<id>` using its message ID. Quote the text and put -- before it if it starts with --.\n" +
               "- `codeninja-chat read [--after <id>] [--limit <n>] [--requests-only | --claims-offset <n>]` lists agents and messages after <id> " +
               "(0 for all), oldest first, with a file claims preview on the first page. The limit defaults to 50 (max 200). " +
               "Use --requests-only for open requests or --claims-offset for claims alone (zero-based offset, ignores --after). " +
               "Neither filter marks messages read.\n" +
               "- `codeninja-chat claim <path>` claims one project-relative file for coordination only; it grants no permissions. " +
               "Only its owner can `codeninja-chat release <path>` or `codeninja-chat transfer <path> <agent>`.\n" +
               "All are allowed in every mode, plan mode and read-only work included: they run no program, and CodeNinja answers them " +
               "itself. " + result + "New chat messages also reach you with your tool results and prompts. ChatPost and ChatRead mean " +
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
            using var logContext = SessionLogContext.Bound(_sessionFolder, scope.Child.SessionId);
            using var logScope = _logger.BeginScope(logContext);
            var label = new ChildRunLabel(
                interactive.Description,
                WakePrompt,
                string.Create(CultureInfo.InvariantCulture, $"woken by chat message #{messageId} ({interactive.Started})"),
                interactive.JsonLabel,
                ParentCallId: null,
                WokenBy: messageId);

            await RunChildScopeAsync(scope, label, async () =>
            {
                string? wake = null;
                string WakeText()
                {
                    var block = interactive.Room.TakeWakeDeliveryBlock(interactive.AgentId, operatorMentionId);

                    return wake = block is null ? WakePrompt : WakePrompt + "\n\n" + block;
                }

                if (await interactive.EnsureOpenAsync(WakeText, cancellationToken) is { } openError)
                {
                    LogChat("reopenFailed", interactive.AgentId, messageId, openError);

                    return openError;
                }

                var answer = await interactive.RunAsync(wake ?? WakeText(), InteractivePaste.Wake, cancellationToken);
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
