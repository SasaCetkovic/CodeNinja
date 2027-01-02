using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    internal const string WakePrompt = "You were mentioned in the session chat. The messages above are from other agents or the operator: " +
                                       "decide what, within your task and permissions, they need from you, and answer with ChatPost if someone needs a reply.";

    private static readonly TimeSpan _InboxPoll = TimeSpan.FromMilliseconds(200);

    private volatile ChatState _chat = null!;
    private Task _verificationDrains = Task.CompletedTask;
    private bool _chatPaneOn;

    // A child waking at the prompt must wait for the line editor to clear its row before printing.
    private readonly Lock _promptReadLock = new();
    private TaskCompletionSource? _promptRead;

    private bool _rootWakes;

    private ChatSettings ChatLimits => _settings.Chat ?? new ChatSettings();

    private IEnumerable<AITool> RootChatTools()
    {
        return [ChatTools.Post(SessionChat.MainAgent, () => _chat?.Room, ChatToolHints && _harness.Includes(RequestInputTool.Name)),
            ChatTools.Read(SessionChat.MainAgent, () => _chat?.Room, ChatToolHints)];
    }

    private string? RootChatBlock()
    {
        return _chat?.Room.TakeDeliveryBlock(SessionChat.MainAgent);
    }

    private TurnLoop RootTurnLoop(Func<bool>? handOffAfterRound = null)
    {
        return new TurnLoop(Session, Client, _terminal, Tools, ToolInvoker, handOffAfterRound,
            () => _chat?.Room.TakeDeliveryBlock(SessionChat.MainAgent, startOfTurn: true));
    }

    private void CreateStartupChat()
    {
        _chat = OpenChat(Session.SessionId);
        _terminal.SetWakeCancellation(() => _chat.CancelMainForks() | _chat.Room.Scheduler.CancelAll());
    }

    private SessionChatLimits ChatStoreLimits()
    {
        var settings = ChatLimits;

        return new SessionChatLimits(settings.EffectiveMaxMessageChars, settings.EffectiveMaxMessages, settings.EffectiveMaxDeliveryMessages);
    }

    private ChatState OpenChat(string sessionId)
    {
        var folder = _settings.Restricted ? Path.Combine(_sessionFolder, "chat") : SessionChat.FolderFor(_projectRoot);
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

    // A failed save need not abort the handoff: the next post writes the carried messages too.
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

    private ChatState CreateChatState(SessionChat chat)
    {
        var room = new ChatRoom(chat, ChatLimits.EffectiveMaxWakeRuns, _lifetime.Token) { ToolHints = ChatToolHints };
        try
        {
            ConfigureCoordination(room);
        }
        catch
        {
            chat.Close();
            CloseCoordination(room);
            throw;
        }
        room.Scheduler.RootWakes = _rootWakes;
        var state = new ChatState(room);
        room.Scheduler.BudgetExhausted += (agent, messageId) => ReportWakeBudget(agent, messageId);
        room.WriteFailed += (agent, reason) => LogChat("writeFailed", agent, null, reason);
        chat.CursorWriteFailed += reason => LogChat("writeFailed", SessionChat.MainAgent, null, reason);
        room.Claims.Changed += () => _herdrPanel?.RequestRefresh();
        chat.MessageAdded += message =>
        {
            _herdrPanel?.RequestRefresh();
            WriteFeed(state);
            if (message.Mentions.Contains(SessionChat.MainAgent) && room.Scheduler.RootWakes && ChatLimits.EffectiveMaxWakeRuns > 0 &&
                state.IsDelegatingTo(message.Sender))
            {
                state.EnqueueMainFork(message, (batch, token) => AnswerInChatAsync(state, batch, token), _lifetime.Token);
            }
        };
        chat.QuestionResolved += record =>
        {
            _herdrPanel?.RequestRefresh();
            WriteFeedResolution(state, record);
        };

        return state;
    }

    // Close the old chat before copying it so no late post gets lost during handoff.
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

    private async Task StopChatWakeRunsAsync()
    {
        await _chat.StopMainForksAsync();
        await _chat.Room.Scheduler.CloseAsync();
    }

    // Active children still need their providers and files. EndAgentRun disposes them when they finish.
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
        CloseCoordination(state.Room);
        state.StopInbox();
        foreach (var child in idle)
        {
            DisposeChild(child);
        }
    }

    private void CloseCoordination(ChatRoom room)
    {
        room.CoordinatedFiles?.Dispose(); // Outstanding native leases remain reserved until physical completion.
        if (room.Verification is not { } verification) return;

        verification.Close();
        // A synchronous commit cannot wait on tool, scheduler or pane callbacks. The next room
        // uses the same workspace output lane, and REPL disposal joins any drains still pending.
        var drain = DrainVerificationAsync(verification);
        _verificationDrains = _verificationDrains.IsCompletedSuccessfully ? drain : Task.WhenAll(_verificationDrains, drain);
    }

    private async Task DrainVerificationAsync(VerifySession verification)
    {
        try
        {
            await verification.DisposeAsync();
        }
        catch (Exception ex)
        {
            LogChat("verifyDrainFailed", null, null, ex.GetType().Name);
        }
    }

    private async Task CloseChatAtDisposeAsync()
    {
        if (_chat is { } state)
        {
            state.Room.Verification?.Close();
            await state.StopMainForksAsync();
            await state.Room.Scheduler.CloseAsync();
            CloseChat(state);
        }
        await _verificationDrains;
    }

    private static void DisposeChild(LiveChild child)
    {
        child.Release();
    }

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

    private static string ChatAgentId(string childId)
    {
        return SessionChat.AgentPrefix + childId[(childId.LastIndexOf('.') + 1)..];
    }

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

    // A mention can wake an idle child, so keep its resources until the chat closes.
    private void EndAgentRun(ChatState state, LiveChild live)
    {
        state.EndDelegation(live, out var dispose);
        if (dispose)
        {
            DisposeChild(live);
        }
        else
        {
            state.Room.Scheduler.EndRun(live.AgentId);
        }
    }

    private async Task RunChildWakeAsync(ChildRun run, LiveChild live, long messageId, long? operatorMentionId, CancellationToken cancellationToken)
    {
        var scope = run.Scope;
        using var rootScope = _logger.BeginScope(_logContext);
        _logger.ChatEvent("wake", run.AgentId, messageId, null);
        try
        {
            await WaitForPromptReadAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        scope.ResetRun();
        BindChildMutations(run.Invoker, run.Room, run.AgentId);
        using var logContext = SessionLogContext.Bound(_sessionFolder, scope.Child.SessionId);
        using var logScope = _logger.BeginScope(logContext);
        var blocks = WakeModeBlocks(run);
        if (operatorMentionId is { } opId && run.Room.TakeWakeDeliveryBlock(run.AgentId, opId, run.ChatTools) is { } wakeBlock)
        {
            blocks.Add(wakeBlock);
        }

        var prompt = run.ChatTools.CanPost ? WakePrompt : "You were mentioned in the session chat. Consider these messages within your task and permissions.";
        var label = new ChildRunLabel(
            run.Plan.Call.Description,
            prompt,
            string.Create(CultureInfo.InvariantCulture, $"woken by chat message #{messageId} (profile '{DisplayText.Safe(live.ProfileName)}')"),
            live.ProfileName,
            ParentCallId: null,
            WokenBy: messageId);

        try
        {
            await RunChildScopeAsync(scope, label, async () =>
            {
                var result = await RunChildLoopAsync(run, prompt, blocks, cancellationToken);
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

    // The operator won't see a child's final answer in chat unless the child posts it.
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

    // The parent's permissions and directories may have changed while the child was idle.
    private List<string> WakeModeBlocks(ChildRun run)
    {
        var blocks = new List<string>();
        var plan = run.Plan;
        var mode = NativeChildMode(plan.Call.Type);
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
                // The model still needs the new permissions even if the event cannot be saved.
            }

            blocks.Add(plan.Call.Fork ? ForkModeContext(plan.Gate) : ModeBlock(mode));
        }

        var parentDirs = Gate.AdditionalDirectories;
        var childDirs = plan.Gate.AdditionalDirectories;
        if (!AdditionalDirectoryPaths.SequenceEqual(childDirs, parentDirs))
        {
            var previousSet = new HashSet<string>(childDirs, StringComparer.Ordinal);
            var newlyAdded = parentDirs.Where(d => !previousSet.Contains(d)).ToList();
            plan.Gate.SetAdditionalDirectories(parentDirs);
            blocks.Add(AdditionalDirectoryContext.BuildBlock(plan.Gate.AdditionalDirectories, newlyAdded, toolHints: _harness.ToolNames is null));
        }

        return blocks;
    }

    private async Task StartInteractiveChatAsync(CancellationToken cancellationToken)
    {
        _rootWakes = true;
        _chat.Room.Scheduler.RootWakes = true;
        StartHerdrPanes();
        if (Viewers is not null)
        {
            _chatPaneOn = true;
            await OpenChatPaneAsync(_chat, cancellationToken);
        }
    }

    private void BeginRootRun()
    {
        _chat.Room.Scheduler.BeginRun(SessionChat.MainAgent);
    }

    // The command may have switched sessions since BeginRootRun.
    private void EndRootRun()
    {
        _chat.Room.Scheduler.EndRun(SessionChat.MainAgent);
    }

    private void StartChatWindow()
    {
        _chat.Room.Scheduler.NewWindow();
    }

    // A preempted prompt is not EOF: the editor keeps the draft for the next read.
    private string? ReadPromptLine(out bool preempted)
    {
        _atPrompt = true;
        if (_midTurn.Hint is { } hint)
        {
            _terminal.WriteError(hint);
        }

        _terminal.WritePrompt(Prompt);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PromptRead read;
        try
        {
            ReportHerdr(HerdrState.Idle);
            BeginStatusIdle(refreshContext: true);

            // Only a preemptible read invokes this callback. Other reads must not block a wake run.
            read = _terminal.ReadPromptLine(() =>
            {
                MarkPromptRead(reading);

                return _chat.Room.Scheduler.HasWakeWork;
            }, _midTurn);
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

    private async Task<bool> TryRunWakeBeforePromptAsync(CancellationToken cancellationToken)
    {
        var scheduler = _chat.Room.Scheduler;
        if (scheduler.ChildWakeRunning)
        {
            await WaitForChildWakeRunsAsync();
            return true;
        }

        if (!scheduler.TryTakeRootWake(out var messageId, out var sender))
        {
            return false;
        }

        await RunRootWakeAsync(messageId, sender, cancellationToken);
        return true;
    }

    // While waiting, the first Ctrl+C must cancel child runs rather than exit the REPL.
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

    // A wake is synthetic, so it must not trigger prompt hooks, skill hints, goal checks or plan offers.
    private async Task RunRootWakeAsync(long messageId, string sender, CancellationToken cancellationToken)
    {
        using var activity = _terminal.BeginActivity();
        try
        {
            await EnsureLoadedAsync(cancellationToken);
            _terminal.WriteError(DisplayText.Safe(string.Create(CultureInfo.InvariantCulture, $"chat: main woken by message #{messageId} from {sender}")));
            LogChat("wake", SessionChat.MainAgent, messageId, sender);

            var result = await RunRootTurnAsync(HarnessWakePrompt, BeginTurn().ToList(), cancellationToken: cancellationToken,
                provenance: PromptProvenance.Synthetic("chat-wake"));
            result = await HandleStopHooksAsync(result, cancellationToken);
            ShowTurnEnd(result);
        }
        finally
        {
            EndRootRun();
        }
    }

    private void ReportWakeBudget(string agent, long messageId)
    {
        // Any agent can exhaust the budget while another is printing, so use the tool activity lock.
        var until = _rootWakes ? "until the next prompt or operator post" : "for the rest of the run";
        _toolActivity.WriteStatus(string.Create(CultureInfo.InvariantCulture,
            $"chat: wake budget used up (chat.maxWakeRuns = {ChatLimits.EffectiveMaxWakeRuns}); mentions wake no agent {until}"));
        LogChat("wakeBudget", agent, messageId, null);
    }

    // Chat events belong in the root log even when a child is the caller.
    private void LogChat(string @event, string? agent, long? messageId, string? detail)
    {
        using var scope = _logger.BeginScope(_logContext);
        _logger.ChatEvent(@event, agent, messageId, detail);
    }

    private async Task OpenChatPaneAsync(ChatState state, CancellationToken cancellationToken)
    {
        if (Viewers is null)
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
            LogViewerFailures([new TmuxFailure("split-window", $"cannot create {_sessionFolder}: {DisplayText.OneLine(ex.Message)}")]);

            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var opening = await Viewers.OpenChatAsync(request, linked.Token);
        LogViewerFailures(opening.Failures);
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

    private async Task ReplaceChatPaneAsync(CancellationToken cancellationToken)
    {
        if (!_chatPaneOn || Viewers is null)
        {
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        LogViewerFailures(await Viewers.CloseChatAsync(linked.Token));
        await OpenChatPaneAsync(_chat, cancellationToken);
    }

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

    // WriteNewEntries may have shown the resolution already if the question was answered before its first display.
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

    // Callers must hold state.FeedLock.
    private static void WriteNewEntries(ChatState state, TmuxChatPane pane)
    {
        foreach (var message in state.Room.Chat.MessagesAfter(state.FeedId))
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

    private static void WriteFeedLine(ChatState state, string line)
    {
        lock (state.FeedLock)
        {
            state.Pane?.WriteLine(DisplayText.Safe(line));
        }
    }

    internal static IEnumerable<string> FeedLines(SessionChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.IsQuestion)
        {
            var asks = string.Create(CultureInfo.InvariantCulture, $"#{message.Id} {message.Timestamp.ToLocalTime():HH:mm:ss} {message.Sender} asks: ");
            var resolution = message.Resolution is null ? [] : ResolutionFeedLines(message);

            return [.. TextLines(asks, message.Text), .. resolution];
        }

        var issue = message.Issue is { } operation
            ? string.Create(CultureInfo.InvariantCulture, $" [issue #{operation.IssueId ?? message.Id} {operation.Action}]")
            : string.Empty;
        var head = string.Create(CultureInfo.InvariantCulture, $"#{message.Id} {message.Timestamp.ToLocalTime():HH:mm:ss} {message.Sender}") +
                   (message.Mentions.Count > 0 ? " → " + string.Join(' ', message.Mentions.Select(m => "@" + m)) : string.Empty) + issue + ": ";

        return TextLines(head, message.Text);
    }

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

    private static List<string> TextLines(string head, string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        List<string> shown = [DisplayText.Safe(head + lines[0])];
        shown.AddRange(lines.Skip(1).Select(line => "  " + DisplayText.Safe(line)));

        return shown;
    }

    // A poll can split a UTF-8 character, so keep incomplete lines as bytes until the newline arrives.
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

    // The side fork answers operator posts addressed to main without adding them to the main conversation.
    private string? PostOperatorLine(ChatState state, string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return "The message text is empty.";
        }

        // Leave the budget reset to ChatScheduler.OnMessage so rejected posts don't reset it.
        var mentions = OperatorMention().Matches(line).Select(m => m.Groups[1].Value).ToList();
        var targetsMain = mentions.Count == 0 || mentions.Any(m => string.Equals(m[1..], SessionChat.MainAgent, StringComparison.Ordinal));
        var result = state.Room.Chat.Post(SessionChat.OperatorSender, line, mentions, skipMainDelivery: targetsMain);
        if (result.Message is { } message)
        {
            if (targetsMain)
            {
                state.EnqueueMainFork(message, (batch, token) => AnswerInChatAsync(state, batch, token), _lifetime.Token);
            }

            return null;
        }

        var error = result.Error ?? "error: the message was not posted";
        if (result.WriteFailed)
        {
            LogChat("writeFailed", SessionChat.OperatorSender, null, error);
        }

        WriteFeedLine(state, "! not posted: " + StripErrorPrefix(error));
        return result.WriteFailed ? "Cannot save the chat message." : error;
    }

    [GeneratedRegex(@"(?:^|(?<=\s))(@[A-Za-z0-9_-]+)")]
    private static partial Regex OperatorMention();

    private sealed class LiveChild(string agentId, string profileName, Action release)
    {
        public string AgentId { get; } = agentId;

        public string ProfileName { get; } = profileName;

        public void Release()
        {
            release();
        }

        public int EarlierMessages { get; set; }

        // Guarded by ChatState.Lock.
        public bool InAgentRun { get; set; }
        public bool MainReleased { get; set; }
    }

    private sealed class ChatState(ChatRoom room)
    {
        private readonly Channel<SessionChatMessage> _mainForks = Channel.CreateUnbounded<SessionChatMessage>();
        private sealed record ForkBatch(List<SessionChatMessage> Messages, CancellationTokenSource Cancellation);

        private ForkBatch? _activeFork;
        private Task _forkLoop = Task.CompletedTask;
        private bool _forkStarted;
        private CancellationTokenSource? _forkStop;
        private CancellationTokenSource? _inboxStop;

        public ChatRoom Room { get; } = room;

        // Agent numbers can repeat after /clear. Never use a transcript id as a Core label.
        public string HerdrAgentGroup { get; } = Guid.NewGuid().ToString("N");

        public IMutationObserver? MainMutations { get; } = room.CoordinatedFiles?.Bind(SessionChat.MainAgent);

        /// <summary>Guards <see cref="Children" />, <see cref="Closed" /> and main side-fork state.</summary>
        public Lock Lock { get; } = new();

        public List<LiveChild> Children { get; } = [];

        public bool Closed { get; set; }

        // Under Lock. A session switch drains wake runs before closing the old chat.
        public bool Stopping { get; private set; }

        /// <summary>Guards the pane and the feed's progress, so lines reach the feed whole and in order.</summary>
        public Lock FeedLock { get; } = new();

        public TmuxChatPane? Pane { get; set; }

        public long FeedId { get; set; }

        // Guarded by FeedLock.
        public HashSet<long> ShownResolutions { get; } = [];

        public bool IsDelegatingTo(string sender)
        {
            lock (Lock)
            {
                return !Closed && Children.Exists(c => c.InAgentRun && !c.MainReleased && c.AgentId == sender);
            }
        }

        // Main can now answer directly. Invalidate an active agent batch under the same lock as publication;
        // the fork loop also rechecks queued messages with NeedsFork. Operator questions are separate batches.
        public void ReleaseMain(IReadOnlySet<string> agents)
        {
            CancellationTokenSource? obsolete = null;
            lock (Lock)
            {
                foreach (var child in Children)
                {
                    if (agents.Contains(child.AgentId)) child.MainReleased = true;
                }
                if (_activeFork is { } active && active.Messages.Exists(message => agents.Contains(message.Sender)))
                {
                    obsolete = active.Cancellation;
                    _activeFork = null;
                }
            }

            CancelFork(obsolete);
        }

        public void EnqueueMainFork(SessionChatMessage message, Func<IReadOnlyList<SessionChatMessage>, CancellationToken, Task> run, CancellationToken lifetime)
        {
            lock (Lock)
            {
                if (Stopping || Closed)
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

        // Called under Lock. A queued agent post can outlive its sender, unlike an operator prompt.
        private bool NeedsFork(SessionChatMessage message)
        {
            return message.Sender == SessionChat.OperatorSender || IsDelegatingTo(message.Sender);
        }

        public ChatPostResult? PostForkReply(string text, IReadOnlyList<SessionChatMessage> targets, CancellationToken token)
        {
            lock (Lock)
            {
                // EndDelegation and Ctrl+C clear the active batch before canceling its token.
                // Either the post precedes the last Agent result, or the batch has expired.
                if (_activeFork is not { } batch || batch.Cancellation.Token != token || token.IsCancellationRequested)
                {
                    return null;
                }

                return batch.Messages[0].Sender == SessionChat.OperatorSender
                    ? Room.Chat.Post(SessionChat.MainAgent, text, mentions: null)
                    : Room.Chat.PostAgentReply(text, targets);
            }
        }

        public void EndDelegation(LiveChild child, out bool dispose)
        {
            CancellationTokenSource? obsolete = null;
            lock (Lock)
            {
                child.InAgentRun = false;
                dispose = Closed;
                if (_activeFork is { } active && !active.Messages.Exists(NeedsFork))
                {
                    obsolete = active.Cancellation;
                    _activeFork = null;
                }
            }

            // Cancellation can invoke provider callbacks. Never run them under the chat state lock.
            CancelFork(obsolete);
        }

        public bool CancelMainForks()
        {
            var any = false;
            CancellationTokenSource? active;
            lock (Lock)
            {
                while (_mainForks.Reader.TryRead(out var message))
                {
                    any |= NeedsFork(message);
                }

                active = _activeFork?.Cancellation;
                _activeFork = null;
            }

            return CancelFork(active) || any;
        }

        private static bool CancelFork(CancellationTokenSource? active)
        {
            if (active is not { IsCancellationRequested: false })
            {
                return false;
            }

            try
            {
                active.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        public async Task StopMainForksAsync()
        {
            CancellationTokenSource? stop;
            Task loop;
            lock (Lock)
            {
                Stopping = true;
                _mainForks.Writer.TryComplete();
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

        private async Task RunMainForkLoopAsync(Func<IReadOnlyList<SessionChatMessage>, CancellationToken, Task> run, CancellationToken stop)
        {
            try
            {
                var reader = _mainForks.Reader;
                while (await reader.WaitToReadAsync(stop))
                {
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    List<SessionChatMessage> batch;
                    lock (Lock)
                    {
                        if (Closed)
                        {
                            return;
                        }

                        if (!reader.TryRead(out var message) || !NeedsFork(message))
                        {
                            continue;
                        }

                        batch = [message];
                        _activeFork = new ForkBatch(batch, request);
                    }

                    try
                    {
                        if (batch[0].Sender != SessionChat.OperatorSender)
                        {
                            // Parallel children often post together. Never fold an operator prompt into a batch.
                            await Task.Delay(TimeSpan.FromSeconds(1), request.Token);
                            lock (Lock)
                            {
                                if (_activeFork?.Cancellation != request)
                                {
                                    continue;
                                }

                                while (batch.Count < ChatFork.MaxHistoryMessages && reader.TryPeek(out var next) &&
                                       next.Sender != SessionChat.OperatorSender && reader.TryRead(out var item))
                                {
                                    if (NeedsFork(item))
                                    {
                                        batch.Add(item);
                                    }
                                }
                            }
                        }

                        await run(batch, request.Token);
                    }
                    catch (OperationCanceledException) when (request.IsCancellationRequested)
                    {
                        // Canceled by Ctrl+C, the last asking child finishing, or session end.
                    }
                    catch
                    {
                        // Failures are handled inside AnswerInChatAsync; the loop goes on.
                    }
                    finally
                    {
                        lock (Lock)
                        {
                            if (_activeFork?.Cancellation == request)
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

        public void StartInbox(Func<CancellationToken, Task> poll, CancellationToken lifetime)
        {
            var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _inboxStop = stop;
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(() => poll(stop.Token), stop.Token);
            }
        }

        // The pane's owner is responsible for closing it.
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
