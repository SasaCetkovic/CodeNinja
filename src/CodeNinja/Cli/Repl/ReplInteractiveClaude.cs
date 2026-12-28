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
    private readonly Lock _claudeLock = new();
    private readonly List<Task> _claudeClosings = [];
    private readonly TimeProvider _claudeTime;
    private bool _interactiveClaude;
    private ClaudeRelayServer? _claudeRelay;
    private string? _claudeRelayFolder;
    private bool _claudeRelayStopped;

    private void DecideInteractiveClaude(bool interactiveRepl)
    {
        if (_settings.Agents?.Claude?.EffectiveInteractive != true)
        {
            return;
        }

        if (InteractiveClaudeBlocker(interactiveRepl, _settings.Tmux?.Enabled == true, _tmuxPanes is not null, OperatingSystem.IsWindows()) is { } blocker)
        {
            _logger.StartupNote($"agents.claude.interactive is on, but {blocker}, so claude sub-agents run in print mode");

            return;
        }

        _interactiveClaude = true;
    }

    internal static string? InteractiveClaudeBlocker(bool interactiveRepl, bool tmuxEnabled, bool tmuxPanes, bool windows)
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

    private async Task<string> RunInteractiveClaudeChildAsync(
        RunnerChild child,
        ChildCall call,
        AgentMode mode,
        string executable,
        CancellationToken cancellationToken)
    {
        var claudeSessionId = Guid.NewGuid().ToString("D");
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
        ClaudeChild? claude = null;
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
                if (StartClaudeRelay() is { } relayError)
                {
                    return relayError;
                }

                claude = new ClaudeChild(this, scope, agent, claudeSessionId, call.Description, child.Label, child.Started, mode, chat.Room,
                    ClaudeRequest(child, call, mode, executable, scope.Child.SessionId, agent));
                await claude.Gate.WaitAsync(cancellationToken);
                if (await claude.StartAsync(resume: false, cancellationToken) is { } startError)
                {
                    return startError;
                }

                RecordExternalUsage(scope.Child, child.Label, child.Runner);
                var started = claude;
                live = JoinChat(chat, agent, call.Description, child.Label,
                    (member, messageId, operatorMentionId, token) => RunClaudeWakeAsync(started, messageId, operatorMentionId, token),
                    () => ReleaseClaude(started));
                claude.Joined(live.EarlierMessages);

                return await claude.RunAsync(call.Prompt, ClaudePaste.Task, cancellationToken);
            }, null, cancellationToken, feedPane: false);
        }
        finally
        {
            // The first run's log closes in the flow that began it; a started child lives on as a chat member.
            scope.CloseLog();
            if (live is null)
            {
                claude?.Abandon();
                scope.Dispose();
            }
            else
            {
                claude!.Gate.Release();
                EndAgentRun(chat, live);
                claude.ArmIdle();
            }
        }
    }

    private ExternalRunRequest ClaudeRequest(RunnerChild child, ChildCall call, AgentMode mode, string executable, string childId, string agent)
    {
        var body = child.Type?.Body;
        var block = ClaudeChatPromptBlock(agent);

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

    internal static string ClaudeChatPromptBlock(string agent)
    {
        return "# Session chat\n\n" +
               $"You are {agent}, a sub-agent of CodeNinja, and a member of its session chat, which the agents of this session share: " +
               "main (the agent that started you), agent-<n> (the other sub-agents) and operator (the human). Use the Bash tool for these " +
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
               "itself. Their result comes back with the prefix `PreToolUse:Bash hook error:`; that prefix is normal, and the text after it " +
               "is the command's result. New chat messages also reach you with your tool results and prompts. ChatPost and ChatRead mean " +
               "`codeninja-chat post` and `codeninja-chat read`; after_id, requests_only=true and claims_offset mean `--after`, `--requests-only` and `--claims-offset`.";
    }

    private string? StartClaudeRelay()
    {
        lock (_claudeLock)
        {
            if (_claudeRelay is not null)
            {
                return null;
            }

            if (_claudeRelayStopped)
            {
                return "error: child failed: the session is ending";
            }

            string? folder = null;
            try
            {
                folder = PrivateRuntimeFolder.Create();
                _claudeRelay = ClaudeRelayServer.Start(folder);
                _claudeRelayFolder = folder;

                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SocketException or PlatformNotSupportedException or ArgumentException)
            {
                if (folder is not null)
                {
                    PrivateRuntimeFolder.TryDelete(folder);
                }

                return "error: child failed: cannot start the claude relay: " + DisplayText.OneLine(ex.Message);
            }
        }
    }

    private void UnregisterClaude(string token)
    {
        lock (_claudeLock)
        {
            _claudeRelay?.Unregister(token);
        }
    }

    private ClaudeRelayServer ClaudeRelay
    {
        get
        {
            lock (_claudeLock)
            {
                return _claudeRelay ?? throw new InvalidOperationException("The claude relay is not running.");
            }
        }
    }

    // An idle timeout can close the pane while the child is still a member of the chat.
    private async Task RunClaudeWakeAsync(ClaudeChild claude, long messageId, long? operatorMentionId, CancellationToken cancellationToken)
    {
        var scope = claude.Scope;
        using var rootScope = _logger.BeginScope(_logContext);
        _logger.ChatEvent("wake", claude.AgentId, messageId, null);
        try
        {
            await WaitForPromptReadAsync(cancellationToken);
            await claude.Gate.WaitAsync(cancellationToken);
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
                claude.Description,
                WakePrompt,
                string.Create(CultureInfo.InvariantCulture, $"woken by chat message #{messageId} ({claude.Started})"),
                claude.JsonLabel,
                ParentCallId: null,
                WokenBy: messageId);

            await RunChildScopeAsync(scope, label, async () =>
            {
                if (await claude.EnsureOpenAsync(cancellationToken) is { } openError)
                {
                    LogChat("reopenFailed", claude.AgentId, messageId, openError);

                    return openError;
                }

                var block = claude.Room.TakeWakeDeliveryBlock(claude.AgentId, operatorMentionId);
                var answer = await claude.RunAsync(block is null ? WakePrompt : WakePrompt + "\n\n" + block, ClaudePaste.Wake, cancellationToken);
                if (operatorMentionId is { } replyTo && scope.Outcome == "completed" && !claude.Room.Chat.HasPostedAfter(claude.AgentId, replyTo))
                {
                    PostFallbackChildReply(claude.Room, claude.AgentId, replyTo, answer);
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
            claude.Gate.Release();
            claude.ArmIdle();
        }
    }

    private void ReleaseClaude(ClaudeChild claude)
    {
        lock (_claudeLock)
        {
            Task closing;
            using (ExecutionContext.SuppressFlow())
            {
                closing = Task.Run(claude.CloseAsync);
            }

            _claudeClosings.Add(closing);
        }
    }

    private async Task StopClaudeRelayAsync()
    {
        Task[] closings;
        lock (_claudeLock)
        {
            _claudeRelayStopped = true;
            closings = [.. _claudeClosings];
        }

        // The closings release their children's tokens, so the relay stops after them.
        await Task.WhenAll(closings);
        ClaudeRelayServer? relay;
        string? folder;
        lock (_claudeLock)
        {
            relay = _claudeRelay;
            folder = _claudeRelayFolder;
            _claudeRelay = null;
            _claudeRelayFolder = null;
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

    private enum ClaudePaste
    {
        Task,
        Wake
    }
}
