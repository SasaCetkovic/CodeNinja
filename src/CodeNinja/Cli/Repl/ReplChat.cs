using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

/// <summary>
///     The session chat: every root session has one shared chat (<see cref="SessionChat" />, saved as
///     <c>.codeninja/chats/&lt;sessionId&gt;.jsonl</c>) that <c>main</c> and each CodeNinja child (<c>agent-&lt;n&gt;</c>) post to
///     and read with <c>ChatPost</c> and <c>ChatRead</c>, and each interactive claude child with its <c>codeninja-chat</c>
///     commands and hooks (<c>ReplInteractiveClaude</c>). Each agent gets its unread messages at its next boundary: the end of
///     its next tool result, or its next user message. A mention wakes an idle agent for one wake run
///     (<see cref="ChatScheduler" />): a child's starts at once, the root's at the REPL's input prompt, preempting a prompt
///     read in progress. Children stay alive, idle, until their session ends. A session switch or the REPL's end cancels
///     and awaits the wake runs, closes the chat and disposes its children. The next session gets a chat of its own: a
///     resumed one its saved chat, <c>/clear</c>'s an empty one, and a handoff's (<c>/handoff</c> or the automatic one) a
///     copy of the closed chat that continues it in the new session's own file, the old file untouched. With tmux panes on,
///     the interactive REPL shows the chat in a pane of its own, and posts each line typed there as <c>operator</c>.
/// </summary>
public partial class Repl
{
    /// <summary>The fixed prompt of a wake turn, after the chat block that delivers what woke the agent.</summary>
    internal const string WakePrompt = "You were mentioned in the session chat. The messages above are from other agents or the operator: " +
                                       "decide what, within your task and permissions, they need from you, and answer with ChatPost if someone needs a reply.";

    // How often the inbox of the chat pane or of a question pane is read for the lines the operator typed.
    private static readonly TimeSpan _InboxPoll = TimeSpan.FromMilliseconds(200);

    // The current session's chat; replaced at each session switch.
    private ChatState _chat = null!;

    // Whether the chat pane is shown: the interactive REPL started it, with tmux panes on.
    private bool _chatPaneOn;

    // Guards _promptRead.
    private readonly Lock _promptReadLock = new();

    // A prompt read that a wake run can preempt, while it runs: completed when it ends. A child's wake run waits for it,
    // so nothing it prints lands on the prompt row before the line editor has cleared it.
    private TaskCompletionSource? _promptRead;

    // Whether mentions may wake the root: only in the interactive REPL.
    private bool _rootWakes;

    /// <summary>The <c>chat.*</c> settings in effect.</summary>
    private ChatSettings ChatLimits => _settings.Chat ?? new ChatSettings();

    /// <summary>The root's tools for the chat, bound to <c>main</c> and to the current session's chat.</summary>
    private IEnumerable<AITool> RootChatTools()
    {
        return [ChatTools.Post(SessionChat.MainAgent, () => _chat?.Room), ChatTools.Read(SessionChat.MainAgent, () => _chat?.Room)];
    }

    /// <summary>The root's unread chat messages as a block for its next tool result or user message; null when there are none.</summary>
    private string? RootChatBlock()
    {
        return _chat?.Room.TakeDeliveryBlock(SessionChat.MainAgent);
    }

    /// <summary>A turn loop for the root session, whose user messages carry the root's unread chat messages.</summary>
    private TurnLoop RootTurnLoop(Func<bool>? handOffAfterRound = null)
    {
        return new TurnLoop(Session, Client, _terminal, Tools, ToolInvoker, handOffAfterRound, RootChatBlock);
    }

    /// <summary>
    ///     The startup session's chat, empty, and the terminal's first Ctrl+C cancelling its wake runs from now on, in the
    ///     REPL and in a one-shot run alike.
    /// </summary>
    private void CreateStartupChat()
    {
        _chat = OpenChat(Session.SessionId);
        _terminal.SetWakeCancellation(() => _chat.CancelMainForks() | _chat.Room.Scheduler.CancelAll());
    }

    /// <summary>The <c>chat.*</c> limits a session chat enforces.</summary>
    private SessionChatLimits ChatStoreLimits()
    {
        var settings = ChatLimits;

        return new SessionChatLimits(settings.EffectiveMaxMessageChars, settings.EffectiveMaxMessages, settings.EffectiveMaxDeliveryMessages);
    }

    /// <summary>
    ///     The chat of <paramref name="sessionId" />: its file loaded when it has one (a resume), otherwise empty. Skipped
    ///     unreadable lines print one warning and log one <c>loadSkipped</c>; a file that cannot be read at all prints one
    ///     warning and leaves the chat empty.
    /// </summary>
    private ChatState OpenChat(string sessionId)
    {
        var folder = SessionChat.FolderFor(_projectRoot);
        var limits = ChatStoreLimits();
        SessionChat chat;
        try
        {
            chat = SessionChat.Open(folder, sessionId, limits, out var skipped);
            if (skipped > 0)
            {
                _terminal.WriteError(DisplayText.Safe(string.Create(CultureInfo.InvariantCulture, $"warning: chat {chat.FilePath}: skipped {skipped} unreadable lines")));
                LogChat("loadSkipped", null, null, string.Create(CultureInfo.InvariantCulture, $"{chat.FilePath}: {skipped} lines"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            chat = new SessionChat(folder, sessionId, limits);
            _terminal.WriteError(DisplayText.Safe($"warning: chat {chat.FilePath}: cannot read it: {ex.Message}"));
            LogChat("loadSkipped", null, null, $"{chat.FilePath}: {DisplayText.OneLine(ex.Message)}");
        }

        return CreateChatState(chat);
    }

    /// <summary>
    ///     A handoff's chat for <paramref name="sessionId" />: <paramref name="previous" />, already closed, continued
    ///     (<see cref="SessionChat.ContinueFrom" />) and saved to its own file at once. A save that fails prints
    ///     <c>warning: chat &lt;path&gt;: cannot save the carried chat: &lt;reason&gt;</c> and logs a <c>writeFailed</c>; the
    ///     chat keeps its messages, and its next post writes them. An empty chat writes nothing.
    /// </summary>
    private ChatState CarryChat(SessionChat previous, string sessionId)
    {
        var chat = SessionChat.ContinueFrom(previous, sessionId, ChatStoreLimits());
        try
        {
            chat.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _terminal.WriteError(DisplayText.Safe($"warning: chat {chat.FilePath}: cannot save the carried chat: {ex.Message}"));
            LogChat("writeFailed", null, null, DisplayText.OneLine(ex.Message));
        }

        return CreateChatState(chat);
    }

    /// <summary>
    ///     <paramref name="chat" /> in a room of its own: its scheduler (the root's wakes as the REPL allows them), and the
    ///     wake budget's line, the <c>writeFailed</c> records and the chat pane's feed wired to it.
    /// </summary>
    private ChatState CreateChatState(SessionChat chat)
    {
        var room = new ChatRoom(chat, ChatLimits.EffectiveMaxWakeRuns, _lifetime.Token);
        room.Scheduler.RootWakes = _rootWakes;
        var state = new ChatState(room);
        room.Scheduler.BudgetExhausted += (agent, messageId) => ReportWakeBudget(agent, messageId);
        room.WriteFailed += (agent, reason) => LogChat("writeFailed", agent, null, reason);
        chat.CursorWriteFailed += reason => LogChat("writeFailed", SessionChat.MainAgent, null, reason);
        chat.MessageAdded += _ => WriteFeed(state);
        chat.QuestionResolved += record => WriteFeedResolution(state, record);

        return state;
    }

    /// <summary>
    ///     The chat side of a session switch (<see cref="SwitchSession" />), whose wake runs <see cref="StopChatWakeRunsAsync" />
    ///     has already ended: the old chat is closed and its idle children disposed. With <paramref name="carry" /> (a
    ///     handoff), the closed chat continues as <paramref name="sessionId" />'s (<see cref="CarryChat" />), so no post can
    ///     land in the old one after the copy; otherwise <paramref name="sessionId" />'s chat, loaded from its file when there
    ///     is one, takes its place. The root stays running when it was, and the wake budget's window goes on.
    /// </summary>
    private void SwapChat(string sessionId, bool carry)
    {
        var previous = _chat;
        var rootRunning = previous.Room.Scheduler.IsRunning(SessionChat.MainAgent);
        CloseChat(previous);
        _chat = carry ? CarryChat(previous.Room.Chat, sessionId) : OpenChat(sessionId);
        _chat.Room.Scheduler.ContinueWindow(previous.Room.Scheduler);
        if (rootRunning)
        {
            _chat.Room.Scheduler.BeginRun(SessionChat.MainAgent);
        }
    }

    /// <summary>
    ///     Before a session switch: the current chat's wake runs and main side forks are canceled and awaited, and its pending
    ///     wakeups dropped; no wakeup starts in it any more.
    /// </summary>
    private async Task StopChatWakeRunsAsync()
    {
        await _chat.StopMainForksAsync();
        await _chat.Room.Scheduler.CloseAsync();
    }

    /// <summary>
    ///     Closes <paramref name="state" />: its chat accepts no post and delivers nothing, its inbox is no longer read, and
    ///     its idle children are disposed (file locks released, providers disposed); a child still in its <c>Agent</c> run
    ///     disposes itself when that run ends.
    /// </summary>
    private void CloseChat(ChatState state)
    {
        List<LiveChild> idle;
        lock (state.Lock)
        {
            state.Closed = true;
            idle = state.Children.Where(c => !c.InAgentRun).ToList();
            state.Children.Clear();
        }

        state.Room.Chat.Close();
        state.StopInbox();
        foreach (var child in idle)
        {
            DisposeChild(child);
        }
    }

    /// <summary>
    ///     The REPL's end: the chat's wake runs are canceled and awaited, the chat is closed, its children disposed and its
    ///     pane closed.
    /// </summary>
    private async Task CloseChatAtDisposeAsync()
    {
        if (_chat is not { } state)
        {
            return;
        }

        await state.StopMainForksAsync();
        await state.Room.Scheduler.CloseAsync();
        CloseChat(state);
    }

    /// <summary>Releases a child that will not run again (<see cref="LiveChild.Release" />).</summary>
    private static void DisposeChild(LiveChild child)
    {
        child.Release();
    }

    /// <summary>Releases a CodeNinja child: its provider client, then its session file and log.</summary>
    private void DisposeChildRun(ChildRun run)
    {
        try
        {
            DisposeIfNotCurrent(run.Client.Provider);
        }
        finally
        {
            run.Scope.Dispose();
        }
    }

    /// <summary><c>agent-&lt;n&gt;</c> for the child <c>&lt;parentId&gt;.&lt;n&gt;</c>.</summary>
    private static string ChatAgentId(string childId)
    {
        return SessionChat.AgentPrefix + childId[(childId.LastIndexOf('.') + 1)..];
    }

    /// <summary>
    ///     Makes a child a member of <paramref name="state" />'s chat as <paramref name="agentId" />, running (its
    ///     <c>Agent</c> run), with its cursor at the chat's last message, and shows <c>* agent-&lt;n&gt; joined:
    ///     &lt;description&gt;</c> in the chat pane. Its wake runs run through <paramref name="wake" /> (given the member, the
    ///     waking message's id and the run's token), and <paramref name="release" /> releases it once it will not run again.
    /// </summary>
    private LiveChild JoinChat(
        ChatState state,
        string agentId,
        string description,
        string profileName,
        Func<LiveChild, long, long?, CancellationToken, Task> wake,
        Action release)
    {
        var live = new LiveChild(agentId, profileName, release) { InAgentRun = true };
        lock (state.Lock)
        {
            state.Children.Add(live);
        }

        // On the schedule first, so a mention as it joins already wakes it.
        state.Room.Scheduler.AddChild(agentId, (messageId, operatorMentionId, token) => wake(live, messageId, operatorMentionId, token));
        live.EarlierMessages = state.Room.Chat.AddMember(agentId, description);
        WriteFeedLine(state, $"* {agentId} joined: {description}");

        return live;
    }

    /// <summary>
    ///     The end of a child's <c>Agent</c> run: it becomes idle, and a pending wakeup starts its first wake run; when its
    ///     session's chat was closed meanwhile, it is disposed instead.
    /// </summary>
    private void EndAgentRun(ChatState state, LiveChild live)
    {
        bool dispose;
        lock (state.Lock)
        {
            live.InAgentRun = false;
            dispose = state.Closed;
        }

        if (dispose)
        {
            DisposeChild(live);
        }
        else
        {
            state.Room.Scheduler.EndRun(live.AgentId);
        }
    }

    /// <summary>
    ///     One wake run of an idle child, on the thread pool: <c>Agent &lt;n&gt;: woken by chat message #&lt;id&gt; (profile
    ///     '&lt;name&gt;')</c>, a turn whose user message is the chat block and <see cref="WakePrompt" />, its
    ///     <c>SubagentStop</c> continuations, then the usual finish line (and the jsonl <c>subagentStart</c> with
    ///     <c>wokenBy</c> and <c>subagentFinish</c>). It runs on the child's own session file, client, tools, gate and
    ///     profile, and logs to the child's log; its <c>wake</c> record goes to the session's. Its mode is derived again, as
    ///     at spawn (its type's, capped by the parent's current one): when that changed it, the gate takes the new mode, the
    ///     child's file records a <c>mode</c> event, and the mode block comes first in the wake message.
    /// </summary>
    private async Task RunChildWakeAsync(ChildRun run, LiveChild live, long messageId, long? operatorMentionId, CancellationToken cancellationToken)
    {
        var scope = run.Scope;
        using var rootScope = _logger.BeginScope(_logContext);
        _logger.ChatEvent("wake", run.AgentId, messageId, null);
        try
        {
            // A wake the operator started at the prompt: the line editor clears its row before the status lines come.
            await WaitForPromptReadAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        scope.ResetRun();
        using var logContext = SessionLogContext.Bound(_sessionFolder, scope.Child.SessionId);
        using var logScope = _logger.BeginScope(logContext);
        var blocks = WakeModeBlocks(run);
        if (operatorMentionId is { } opId && run.Room.TakeWakeDeliveryBlock(run.AgentId, opId) is { } wakeBlock)
        {
            blocks.Add(wakeBlock);
        }

        var label = new ChildRunLabel(
            run.Plan.Call.Description,
            WakePrompt,
            string.Create(CultureInfo.InvariantCulture, $"woken by chat message #{messageId} (profile '{DisplayText.Safe(live.ProfileName)}')"),
            live.ProfileName,
            ParentCallId: null,
            WokenBy: messageId);

        try
        {
            await RunChildScopeAsync(scope, label, async () =>
            {
                var result = await RunChildLoopAsync(run, WakePrompt, blocks, cancellationToken);
                var answer = ChildAnswer(scope, result, cancellationToken);
                if (operatorMentionId is { } replyTo && scope.Outcome == "completed" && !run.Room.Chat.HasPostedAfter(run.AgentId, replyTo))
                {
                    PostFallbackChildReply(run.Room, run.AgentId, replyTo, answer);
                }

                return answer;
            }, null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Canceled with its session or by Ctrl+C; its finish line says so.
        }
    }

    /// <summary>
    ///     Posts a sub-agent's completed wake answer to the session chat when the child was woken for an operator mention and
    ///     finished without calling <c>ChatPost</c> (or <c>codeninja-chat post</c>).
    /// </summary>
    private void PostFallbackChildReply(ChatRoom room, string agentId, long operatorMentionId, string answer)
    {
        var text = ChatFork.FitMessage(answer, ChatLimits.EffectiveMaxMessageChars);
        if (text.Length == 0)
        {
            return;
        }

        var posted = room.Chat.Post(agentId, text, mentions: null);
        if (posted.WriteFailed)
        {
            LogChat("writeFailed", agentId, operatorMentionId, posted.Error);
        }
    }

    /// <summary>
    ///     A wake run's leading blocks: mode when the child's capped mode changed, and additional directories when the
    ///     parent's active directory set changed since the child last ran.
    /// </summary>
    private List<string> WakeModeBlocks(ChildRun run)
    {
        var blocks = new List<string>();
        var plan = run.Plan;
        var mode = ChildMode(plan.Call.Type);
        if (mode != plan.Gate.Mode)
        {
            plan.Gate.Mode = mode;
            run.Scope.Mode = mode;
            try
            {
                run.Scope.Store.AppendModeEvent(mode.ToWire());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The block still tells the model; the file misses the event, as a root turn's does when it cannot write it.
            }

            blocks.Add(plan.Call.Fork ? ForkModeContext(plan.Gate) : mode.ContextBlock(_shellTool));
        }

        var parentDirs = Gate.AdditionalDirectories;
        var childDirs = plan.Gate.AdditionalDirectories;
        if (!AdditionalDirectoryPaths.SequenceEqual(childDirs, parentDirs))
        {
            var previousSet = new HashSet<string>(childDirs, ProjectPaths.Comparer);
            var newlyAdded = parentDirs.Where(d => !previousSet.Contains(d)).ToList();
            plan.Gate.SetAdditionalDirectories(parentDirs);
            blocks.Add(AdditionalDirectoryContext.BuildBlock(plan.Gate.AdditionalDirectories, newlyAdded));
        }

        return blocks;
    }

    /// <summary>
    ///     The interactive REPL's chat: mentions may wake the root from now on, and with tmux panes on, the chat pane opens,
    ///     before the first prompt.
    /// </summary>
    private async Task StartInteractiveChatAsync(CancellationToken cancellationToken)
    {
        _rootWakes = true;
        _chat.Room.Scheduler.RootWakes = true;
        if (_tmuxPanes is not null)
        {
            _chatPaneOn = true;
            await OpenChatPaneAsync(_chat, cancellationToken);
        }
    }

    /// <summary>The root becomes running for a line of input: its turn, a command, or a wake turn.</summary>
    private void BeginRootRun()
    {
        _chat.Room.Scheduler.BeginRun(SessionChat.MainAgent);
    }

    /// <summary>The root is idle again, in the current session's chat (a line may have switched sessions).</summary>
    private void EndRootRun()
    {
        _chat.Room.Scheduler.EndRun(SessionChat.MainAgent);
    }

    /// <summary>A line was submitted at the input prompt: the wake budget starts a new window.</summary>
    private void StartChatWindow()
    {
        _chat.Room.Scheduler.NewWindow();
    }

    /// <summary>
    ///     Reads one line at the REPL prompt, the only place where Shift+Tab rotates the mode (<see cref="RotatePrompt" />).
    ///     On an interactive terminal a wake run that becomes startable while it waits for a key ends the read
    ///     (<paramref name="preempted" />), with the prompt row cleared and the draft kept for the next read.
    /// </summary>
    private string? ReadPromptLine(out bool preempted)
    {
        _atPrompt = true;
        _terminal.WritePrompt(Prompt);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PromptRead read;
        try
        {
            ReportHerdr(HerdrState.Idle);
            BeginStatusIdle(refreshContext: true);

            // The editor asks only while a read can be preempted: the first ask marks it so.
            read = _terminal.ReadPromptLine(() =>
            {
                MarkPromptRead(reading);

                return _chat.Room.Scheduler.HasWakeWork;
            });
        }
        finally
        {
            lock (_promptReadLock)
            {
                if (_promptRead == reading)
                {
                    _promptRead = null;
                }
            }

            reading.TrySetResult();
            _atPrompt = false;
            EndStatusIdle();
            ReportHerdr(HerdrState.Working);
        }

        preempted = read.Preempted;

        return read.Line;
    }

    /// <summary>Marks <paramref name="reading" /> as the prompt read in progress that a wake run will preempt.</summary>
    private void MarkPromptRead(TaskCompletionSource reading)
    {
        lock (_promptReadLock)
        {
            if (!reading.Task.IsCompleted)
            {
                _promptRead ??= reading;
            }
        }
    }

    /// <summary>
    ///     Waits until no preemptible prompt read is in progress: a wake run that has just started preempts it within
    ///     moments, and only then may write to the main terminal.
    /// </summary>
    private async Task WaitForPromptReadAsync(CancellationToken cancellationToken)
    {
        Task? reading;
        lock (_promptReadLock)
        {
            reading = _promptRead?.Task;
        }

        if (reading is not null)
        {
            await reading.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    ///     The REPL's step before it draws its input prompt: while a child wake run runs, it waits; while the root's wake run
    ///     is startable, it runs it. It returns once no wake run is running or startable.
    /// </summary>
    private async Task RunWakeRunsBeforePromptAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var scheduler = _chat.Room.Scheduler;
            if (scheduler.ChildWakeRunning)
            {
                await WaitForChildWakeRunsAsync();

                continue;
            }

            if (!scheduler.TryTakeRootWake(out var messageId, out var sender))
            {
                return;
            }

            await RunRootWakeAsync(messageId, sender, cancellationToken);
        }
    }

    /// <summary>
    ///     Waits until no child wake run is running. A first Ctrl+C meanwhile cancels them (and a second exits): true when
    ///     it did.
    /// </summary>
    private async Task<bool> WaitForChildWakeRunsAsync()
    {
        var scheduler = _chat.Room.Scheduler;
        if (!scheduler.ChildWakeRunning)
        {
            return false;
        }

        using var cancel = new CancellationTokenSource();
        using (_terminal.RegisterTurnCancellation(cancel))
        {
            await scheduler.WaitForChildWakesAsync();
        }

        return cancel.IsCancellationRequested;
    }

    /// <summary>
    ///     The root's wake turn: <c>chat: main woken by message #&lt;id&gt; from &lt;sender&gt;</c> on stderr, then one user
    ///     message with the mode block (when the mode changed), the chat block and <see cref="WakePrompt" />. No
    ///     UserPromptSubmit hook and no skill hint run; the Stop hooks and their continuations do, then the context meter is
    ///     shown. There is no goal check and no plan offer.
    /// </summary>
    private async Task RunRootWakeAsync(long messageId, string sender, CancellationToken cancellationToken)
    {
        using var activity = _terminal.BeginActivity();
        try
        {
            await EnsureLoadedAsync(cancellationToken);
            _terminal.WriteError(DisplayText.Safe(string.Create(CultureInfo.InvariantCulture, $"chat: main woken by message #{messageId} from {sender}")));
            LogChat("wake", SessionChat.MainAgent, messageId, sender);

            var result = await RunRootTurnAsync(WakePrompt, BeginTurn().ToList(), cancellationToken: cancellationToken,
                provenance: PromptProvenance.Synthetic("chat-wake"));
            result = await HandleStopHooksAsync(result, cancellationToken);
            ShowTurnEnd(result);
        }
        finally
        {
            EndRootRun();
        }
    }

    /// <summary>
    ///     The first wakeup a window's budget drops: one stderr line and one <c>wakeBudget</c> record. Later mentions are stored
    ///     and wait, unread, for their members' boundaries.
    /// </summary>
    private void ReportWakeBudget(string agent, long messageId)
    {
        // Under the tool activity lock, as it can come from any agent's tool call while others write their lines. A one-shot
        // run is one window, for its whole run.
        var until = _rootWakes ? "until the next prompt or operator post" : "for the rest of the run";
        _toolActivity.WriteStatus(string.Create(CultureInfo.InvariantCulture,
            $"chat: wake budget used up (chat.maxWakeRuns = {ChatLimits.EffectiveMaxWakeRuns}); mentions wake no agent {until}"));
        LogChat("wakeBudget", agent, messageId, null);
    }

    /// <summary>One <c>chat</c> record in the session's own log, whichever flow it happens in.</summary>
    private void LogChat(string @event, string? agent, long? messageId, string? detail)
    {
        using var scope = _logger.BeginScope(_logContext);
        _logger.ChatEvent(@event, agent, messageId, detail);
    }

    /// <summary>
    ///     Opens <paramref name="state" />'s chat pane, writes its history, and starts reading its inbox. A failed tmux command
    ///     logs a <c>tmux</c> record and opens no pane.
    /// </summary>
    private async Task OpenChatPaneAsync(ChatState state, CancellationToken cancellationToken)
    {
        if (_tmuxPanes is null)
        {
            return;
        }

        var sessionId = state.Room.Chat.SessionId;
        var request = new TmuxChatRequest(
            Path.Combine(_sessionFolder, sessionId + ".chat.pane"),
            Path.Combine(_sessionFolder, sessionId + ".chat.inbox"));
        try
        {
            Directory.CreateDirectory(_sessionFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogTmuxFailures([new TmuxFailure("split-window", $"cannot create {_sessionFolder}: {DisplayText.OneLine(ex.Message)}")]);

            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var opening = await _tmuxPanes.OpenChatAsync(request, linked.Token);
        LogTmuxFailures(opening.Failures);
        if (opening.Pane is not { } pane)
        {
            return;
        }

        lock (state.FeedLock)
        {
            state.Pane = pane;
        }

        WriteFeed(state);
        state.StartInbox(token => PollInboxAsync(pane.InboxPath, line => PostOperatorLine(state, line), token), _lifetime.Token);
    }

    /// <summary>
    ///     After a session switch in the interactive REPL: the old session's chat pane is killed (its feed and inbox deleted)
    ///     and a new one shows the new session's chat.
    /// </summary>
    private async Task ReplaceChatPaneAsync(CancellationToken cancellationToken)
    {
        if (!_chatPaneOn || _tmuxPanes is null)
        {
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        LogTmuxFailures(await _tmuxPanes.CloseChatAsync(linked.Token));
        await OpenChatPaneAsync(_chat, cancellationToken);
    }

    /// <summary>
    ///     Appends the messages and question records the chat pane has not shown yet, in id order: a record already resolved
    ///     with its resolution line.
    /// </summary>
    private static void WriteFeed(ChatState state)
    {
        lock (state.FeedLock)
        {
            if (state.Pane is { } pane)
            {
                WriteNewEntries(state, pane);
            }
        }
    }

    /// <summary>
    ///     After a question record resolved: the entries the pane has not shown yet, then the record's resolution line when
    ///     the pane showed the record open. Each line is written once.
    /// </summary>
    private static void WriteFeedResolution(ChatState state, SessionChatMessage record)
    {
        lock (state.FeedLock)
        {
            if (state.Pane is not { } pane)
            {
                return;
            }

            WriteNewEntries(state, pane);
            if (record.Id <= state.FeedId && state.ShownResolutions.Add(record.Id))
            {
                foreach (var line in ResolutionFeedLines(record))
                {
                    pane.WriteLine(line);
                }
            }
        }
    }

    /// <summary>Writes the entries above <see cref="ChatState.FeedId" />. Callers hold <see cref="ChatState.FeedLock" />.</summary>
    private static void WriteNewEntries(ChatState state, TmuxChatPane pane)
    {
        foreach (var message in state.Room.Chat.Messages.Where(m => m.Id > state.FeedId))
        {
            foreach (var line in FeedLines(message))
            {
                pane.WriteLine(line);
            }

            if (message.Resolution is not null)
            {
                state.ShownResolutions.Add(message.Id);
            }

            state.FeedId = message.Id;
        }
    }

    /// <summary>Appends one notice line (a member joined, a line not posted) to the chat pane, made safe to show.</summary>
    private static void WriteFeedLine(ChatState state, string line)
    {
        lock (state.FeedLock)
        {
            state.Pane?.WriteLine(DisplayText.Safe(line));
        }
    }

    /// <summary>
    ///     A message as the chat pane shows it: <c>#&lt;id&gt; &lt;HH:mm:ss&gt; &lt;sender&gt;[ → @a @b]: &lt;text&gt;</c>, local
    ///     time, each further line of the text indented two spaces, every line made safe to show. A question record shows
    ///     its ask line, <c>#&lt;id&gt; &lt;HH:mm:ss&gt; agent-&lt;n&gt; asks: &lt;question&gt;</c>, and, once resolved, its
    ///     resolution line (<see cref="ResolutionFeedLines" />).
    /// </summary>
    internal static IEnumerable<string> FeedLines(SessionChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.IsQuestion)
        {
            var asks = string.Create(CultureInfo.InvariantCulture, $"#{message.Id} {message.Timestamp.ToLocalTime():HH:mm:ss} {message.Sender} asks: ");
            var resolution = message.Resolution is null ? [] : ResolutionFeedLines(message);

            return [.. TextLines(asks, message.Text), .. resolution];
        }

        var head = string.Create(CultureInfo.InvariantCulture, $"#{message.Id} {message.Timestamp.ToLocalTime():HH:mm:ss} {message.Sender}") +
                   (message.Mentions.Count > 0 ? " → " + string.Join(' ', message.Mentions.Select(m => "@" + m)) : string.Empty) + ": ";

        return TextLines(head, message.Text);
    }

    /// <summary>
    ///     A resolved record's resolution line: <c>#&lt;id&gt; &lt;HH:mm:ss&gt; &lt;label&gt;[: &lt;answer&gt;]</c> at the
    ///     resolution's local time, the label as <see cref="SessionChat.ResolutionLabel" /> gives it, each further line of the
    ///     answer indented two spaces; nothing for an open record.
    /// </summary>
    internal static IEnumerable<string> ResolutionFeedLines(SessionChatMessage record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Resolution is not { } resolution)
        {
            return [];
        }

        var head = string.Create(CultureInfo.InvariantCulture, $"#{record.Id} {resolution.Timestamp.ToLocalTime():HH:mm:ss} ") +
                   SessionChat.ResolutionLabel(resolution.Source);

        return resolution.Answer is { } answer ? TextLines(head + ": ", answer) : [DisplayText.Safe(head)];
    }

    /// <summary><paramref name="head" /> with the text's first line, then each further line indented two spaces, all made safe to show.</summary>
    private static List<string> TextLines(string head, string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        List<string> shown = [DisplayText.Safe(head + lines[0])];
        shown.AddRange(lines.Skip(1).Select(line => "  " + DisplayText.Safe(line)));

        return shown;
    }

    /// <summary>
    ///     Reads a pane's inbox (<paramref name="inboxPath" />) every 200 ms until <paramref name="cancellationToken" /> is
    ///     canceled, and hands each complete line, blank ones included, without its line break, to <paramref name="line" />:
    ///     the chat pane posts it as <c>operator</c>, a question pane takes it as an answer or a follow-up. A failed read logs one
    ///     <c>inboxFailed</c> record and is tried again.
    /// </summary>
    private async Task PollInboxAsync(string inboxPath, Action<string> line, CancellationToken cancellationToken)
    {
        long offset = 0;
        var partial = new List<byte>();
        var reported = false;
        while (true)
        {
            try
            {
                await Task.Delay(_InboxPoll, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            byte[] read;
            try
            {
                await using var inbox = new FileStream(inboxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (inbox.Length <= offset)
                {
                    continue;
                }

                inbox.Seek(offset, SeekOrigin.Begin);
                read = new byte[inbox.Length - offset];
                await inbox.ReadExactlyAsync(read, cancellationToken);
                offset += read.Length;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!reported)
                {
                    reported = true;
                    LogChat("inboxFailed", SessionChat.OperatorSender, null, $"{inboxPath}: {DisplayText.OneLine(ex.Message)}");
                }

                continue;
            }

            partial.AddRange(read);
            int newline;
            while ((newline = partial.IndexOf((byte)'\n')) >= 0)
            {
                var text = Encoding.UTF8.GetString(partial.GetRange(0, newline).ToArray()).TrimEnd('\r');
                partial.RemoveRange(0, newline + 1);
                line(text);
            }
        }
    }

    /// <summary>
    ///     Posts one line the operator typed in the chat pane, with the same limits as an agent's post; its <c>@&lt;id&gt;</c>
    ///     tokens (at the line's start or after whitespace) are its mentions. Once stored, it starts a new wake budget window.
    ///     A line mentioning <c>@main</c>, or with no <c>@mention</c> at all, is answered by <c>main</c>'s ephemeral side fork
    ///     directly in the chat without touching <c>main</c>'s main conversation. A rejected line shows
    ///     <c>! not posted: &lt;reason&gt;</c> in the pane and starts none; a line is never a prompt.
    /// </summary>
    private void PostOperatorLine(ChatState state, string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        // A stored operator post starts a new wake budget window (ChatScheduler.OnMessage); a rejected line does not.
        var mentions = OperatorMention().Matches(line).Select(m => m.Groups[1].Value).ToList();
        var targetsMain = mentions.Count == 0 || mentions.Any(m => string.Equals(m[1..], SessionChat.MainAgent, StringComparison.Ordinal));
        var result = state.Room.Chat.Post(SessionChat.OperatorSender, line, mentions, skipMainDelivery: targetsMain);
        if (result.Message is { } message)
        {
            if (targetsMain)
            {
                state.EnqueueMainFork(message, (msg, token) => AnswerOperatorInChatAsync(state, msg, token), _lifetime.Token);
            }

            return;
        }

        var error = result.Error ?? "error: the message was not posted";
        if (result.WriteFailed)
        {
            LogChat("writeFailed", SessionChat.OperatorSender, null, error);
        }

        WriteFeedLine(state, "! not posted: " + StripErrorPrefix(error));
    }

    /// <summary>An <c>@&lt;id&gt;</c> token at the start of a line or after whitespace; group 1 is the token with its <c>@</c>.</summary>
    [GeneratedRegex(@"(?:^|(?<=\s))(@[A-Za-z0-9_-]+)")]
    private static partial Regex OperatorMention();

    /// <summary>
    ///     A child alive in a session chat, a CodeNinja child or an interactive claude child: its roster id, the profile (or
    ///     runner) its status lines name, how many messages the chat held when it joined, whether its <c>Agent</c> run is
    ///     still going, and how it is released once it will not run again.
    /// </summary>
    private sealed class LiveChild(string agentId, string profileName, Action release)
    {
        public string AgentId { get; } = agentId;

        public string ProfileName { get; } = profileName;

        /// <summary>Releases the child: a CodeNinja child's client and file, a claude child's pane and file.</summary>
        public void Release()
        {
            release();
        }

        public int EarlierMessages { get; set; }

        /// <summary>True during its <c>Agent</c> run; guarded by its chat's <see cref="ChatState.Lock" />.</summary>
        public bool InAgentRun { get; set; }
    }

    /// <summary>
    ///     One session's chat in the REPL: the room (chat and scheduler), its live children, and its pane with the feed's
    ///     progress and the inbox reader.
    /// </summary>
    private sealed class ChatState(ChatRoom room)
    {
        private readonly Channel<SessionChatMessage> _mainForks = Channel.CreateUnbounded<SessionChatMessage>(new UnboundedChannelOptions { SingleReader = true });
        private CancellationTokenSource? _activeFork;
        private Task _forkLoop = Task.CompletedTask;
        private bool _forkStarted;
        private CancellationTokenSource? _forkStop;
        private CancellationTokenSource? _inboxStop;

        public ChatRoom Room { get; } = room;

        /// <summary>Guards <see cref="Children" />, <see cref="Closed" /> and main side-fork state.</summary>
        public Lock Lock { get; } = new();

        public List<LiveChild> Children { get; } = [];

        public bool Closed { get; set; }

        /// <summary>Guards the pane and the feed's progress, so lines reach the feed whole and in order.</summary>
        public Lock FeedLock { get; } = new();

        /// <summary>The chat pane; null while none is open.</summary>
        public TmuxChatPane? Pane { get; set; }

        /// <summary>The highest message id the pane shows.</summary>
        public long FeedId { get; set; }

        /// <summary>The question records whose resolution line the pane shows; guarded by <see cref="FeedLock" />.</summary>
        public HashSet<long> ShownResolutions { get; } = [];

        /// <summary>Queues an operator message for <c>main</c>'s ephemeral side fork, processed in order one at a time.</summary>
        public void EnqueueMainFork(SessionChatMessage message, Func<SessionChatMessage, CancellationToken, Task> run, CancellationToken lifetime)
        {
            lock (Lock)
            {
                if (Closed)
                {
                    return;
                }

                if (!_forkStarted)
                {
                    _forkStarted = true;
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    _forkStop = stop;
                    using (ExecutionContext.SuppressFlow())
                    {
                        _forkLoop = Task.Run(() => RunMainForkLoopAsync(run, stop.Token), stop.Token);
                    }
                }
            }

            _mainForks.Writer.TryWrite(message);
        }

        /// <summary>Cancels any in-flight or queued <c>main</c> side fork (Ctrl+C); returns true when anything was canceled.</summary>
        public bool CancelMainForks()
        {
            var any = false;
            while (_mainForks.Reader.TryRead(out _))
            {
                any = true;
            }

            CancellationTokenSource? active;
            lock (Lock)
            {
                active = _activeFork;
            }

            if (active is { IsCancellationRequested: false })
            {
                try
                {
                    active.Cancel();
                    any = true;
                }
                catch (ObjectDisposedException)
                {
                }
            }

            return any;
        }

        /// <summary>Stops and awaits <c>main</c>'s side-fork loop for session close or switch.</summary>
        public async Task StopMainForksAsync()
        {
            _mainForks.Writer.TryComplete();
            CancellationTokenSource? stop;
            Task loop;
            lock (Lock)
            {
                stop = _forkStop;
                _forkStop = null;
                loop = _forkLoop;
            }

            if (stop is not null)
            {
                try
                {
                    await stop.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            try
            {
                await loop;
            }
            catch
            {
                // Shutdown never throws.
            }

            stop?.Dispose();
        }

        private async Task RunMainForkLoopAsync(Func<SessionChatMessage, CancellationToken, Task> run, CancellationToken stop)
        {
            try
            {
                await foreach (var message in _mainForks.Reader.ReadAllAsync(stop))
                {
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    lock (Lock)
                    {
                        if (Closed)
                        {
                            return;
                        }

                        _activeFork = request;
                    }

                    try
                    {
                        await run(message, request.Token);
                    }
                    catch (OperationCanceledException) when (request.IsCancellationRequested)
                    {
                        // Canceled by Ctrl+C or session end; keep serving later messages unless stopped.
                    }
                    catch
                    {
                        // Failures are handled inside AnswerOperatorInChatAsync; the loop goes on.
                    }
                    finally
                    {
                        lock (Lock)
                        {
                            if (_activeFork == request)
                            {
                                _activeFork = null;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        /// <summary>Starts reading the pane's inbox on the thread pool, without the caller's flow, until it is stopped.</summary>
        public void StartInbox(Func<CancellationToken, Task> poll, CancellationToken lifetime)
        {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _inboxStop = stop;
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(() => poll(stop.Token), stop.Token);
            }
        }

        /// <summary>Stops reading the inbox, and lets the feed go: the pane is closed by its owner.</summary>
        public void StopInbox()
        {
            try
            {
                _inboxStop?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            _inboxStop?.Dispose();
            _inboxStop = null;

            lock (FeedLock)
            {
                Pane = null;
            }
        }
    }
}
