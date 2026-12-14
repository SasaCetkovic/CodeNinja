using System.Globalization;
using System.Net.Sockets;
using CodeNinja.Agents;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     Interactive claude children (<c>agents.claude.interactive</c>): in the interactive REPL with tmux panes, off Windows,
///     every claude child runs an interactive <c>claude</c> in its own tmux pane instead of <c>claude -p</c>
///     (<see cref="ClaudeChild" />). CodeNinja pastes the task into the pane; the child's Claude Code hooks call the hidden
///     <c>codeninja claude-relay hook</c>, which reaches the REPL's relay (<see cref="ClaudeRelayServer" />, started with the
///     first such child) over a private Unix socket: <c>SessionStart</c> says it is ready, <c>Stop</c> returns the answer,
///     <c>PostToolUse</c> counts its calls and delivers chat messages, and <c>PreToolUse</c> answers its
///     <c>codeninja-chat</c> commands. The child is a member of the session chat; a mention wakes it by pasting a wake
///     prompt. An idle child's pane closes after <c>agents.claude.idleMinutes</c>, and a mention reopens it with
///     <c>--resume</c>. When its session ends, it gets <c>/exit</c>, and <c>kill-pane</c> after 5 s. When the setting is on
///     and a condition fails, one <c>startup-note</c> names it, and claude children run in print mode as before.
/// </summary>
public partial class Repl
{
    /// <summary>The result of a claude child that never reported <c>SessionStart</c>.</summary>
    internal const string ClaudeDidNotStart = "error: child failed: claude did not start";

    /// <summary>The status line while a dialog waits for the user, after <c>Agent &lt;n&gt;: </c>.</summary>
    internal const string ClaudeDialogLeft = "answer Claude Code's dialog in its pane";

    // The claude children's dialog decision point.
    private readonly ClaudeDialogPoint _claudeDialogPoint = new();

    // Guards the relay, its folder, the closings and whether the relay has stopped.
    private readonly Lock _claudeLock = new();

    // The claude children's closings at the end of their sessions, which the REPL's disposal awaits.
    private readonly List<Task> _claudeClosings = [];

    // The clock of the claude children's waits and idle timers (ReplOptions.ClaudeTime).
    private readonly TimeProvider _claudeTime;

    // Whether claude children run interactively: decided when the interactive REPL starts.
    private bool _interactiveClaude;

    // The relay, started with the first interactive claude child; null before, and once stopped.
    private ClaudeRelayServer? _claudeRelay;
    private string? _claudeRelayFolder;
    private bool _claudeRelayStopped;

    /// <summary>
    ///     Decides, once, whether claude children run interactively: only with <c>agents.claude.interactive</c> on, in the
    ///     interactive REPL (<paramref name="interactiveRepl" />), with tmux panes, and off Windows. With the setting on and
    ///     a condition failing, one <c>startup-note</c> names it.
    /// </summary>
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

    /// <summary>
    ///     The first condition of interactive claude children that fails, as the <c>startup-note</c> names it; null when
    ///     they all hold.
    /// </summary>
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

    /// <summary>
    ///     Runs <paramref name="call" /> as an interactive claude child, after <see cref="RunRunnerChildAsync" />'s checks:
    ///     its file (whose header records the Claude Code session id), its pane, the task pasted, the answer from its
    ///     <c>Stop</c>, then its <c>SubagentStop</c> continuations. It joins the session chat once <c>claude</c> has
    ///     started, and then lives on, idle, until its session ends; a child whose <c>claude</c> did not start is released.
    /// </summary>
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
            AgentType: child.Type?.Name ?? "",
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
            var agent = ChatAgentId(scope.Child.SessionId);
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

    /// <summary>
    ///     The claude run of <paramref name="call" />: the print-mode request's model, effort, mode, tools and session name,
    ///     with the session chat's prompt block (<see cref="ClaudeChatPromptBlock" />) after the type's body.
    /// </summary>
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

    /// <summary>
    ///     The fixed block an interactive claude child's appended system prompt ends with: who it is in the session chat, the
    ///     <c>codeninja-chat</c> commands, that they are allowed in every mode and run no program, that their
    ///     <c>PreToolUse:Bash hook error:</c> prefix is normal, and what <c>ChatPost</c>, <c>ChatRead</c> and <c>after_id</c>
    ///     in chat texts mean for it.
    /// </summary>
    internal static string ClaudeChatPromptBlock(string agent)
    {
        return "# Session chat\n\n" +
               $"You are {agent}, a sub-agent of CodeNinja, and a member of its session chat, which the agents of this session share: " +
               "main (the agent that started you), agent-<n> (the other sub-agents) and operator (the human). You use it with two shell " +
               "commands, run with the Bash tool, one command per call and nothing else in that call (no ;, |, &&, redirection or $(...)):\n" +
               $"- `codeninja-chat post [--mention <agent>]... [--] <text>` posts <text> to the chat as {agent}; each --mention names an " +
               "agent to notify (main or agent-<n>), which wakes it when it is idle. Quote the text as one shell word, or put -- before it.\n" +
               "- `codeninja-chat read [--after <id>] [--limit <n>]` lists the agents and the messages after message <id> (0 for all), " +
               "oldest first, at most <n> (50 when omitted).\n" +
               "Both are allowed in every mode, plan mode and read-only work included: they run no program, and CodeNinja answers them " +
               "itself. Their result comes back with the prefix `PreToolUse:Bash hook error:`; that prefix is normal, and the text after it " +
               "is the command's result. New chat messages also reach you with your tool results and prompts. Chat texts may name the " +
               "tools ChatPost and ChatRead and the argument after_id: for you they mean `codeninja-chat post`, `codeninja-chat read` " +
               "and `--after`.";
    }

    /// <summary>
    ///     Starts the relay when it is not running yet: an owner-only folder and its socket. Null when it runs, else the
    ///     child's <c>error:</c> result.
    /// </summary>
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

    /// <summary>Stops serving the claude child of <paramref name="token" />, when the relay still runs.</summary>
    private void UnregisterClaude(string token)
    {
        lock (_claudeLock)
        {
            _claudeRelay?.Unregister(token);
        }
    }

    /// <summary>The running relay; only called once <see cref="StartClaudeRelay" /> has started it.</summary>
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

    /// <summary>
    ///     One wake run of an idle claude child, on the thread pool: <c>Agent &lt;n&gt;: woken by chat message #&lt;id&gt;
    ///     (…)</c>, its pane reopened with <c>--resume</c> when it was closed (a failure ends the run and logs one
    ///     <c>reopenFailed</c> record), then <see cref="Repl.WakePrompt" />, a blank line and the chat block pasted as one
    ///     prompt, the answer from its next <c>Stop</c>, its <c>SubagentStop</c> continuations and the finish line.
    /// </summary>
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

    /// <summary>
    ///     Releases a claude child whose session ended: in the background, its pane gets <c>/exit</c> and <c>kill-pane</c>
    ///     after 5 s when still there, then its token and file are released. The REPL's disposal awaits it.
    /// </summary>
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

    /// <summary>
    ///     The REPL's end: waits for the claude children's closings, then stops the relay and deletes its folder. Nothing
    ///     starts the relay again.
    /// </summary>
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

    /// <summary>What CodeNinja pastes into a claude child's pane: its task, or a wake prompt.</summary>
    private enum ClaudePaste
    {
        Task,
        Wake
    }
}
