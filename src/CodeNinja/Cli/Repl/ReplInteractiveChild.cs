using System.Text.Json;
using System.Threading.Channels;
using CodeNinja.Agents;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Cli;

public partial class Repl
{
    // Startup includes time spent answering dialogs before SessionStart.
    internal static readonly TimeSpan InteractiveStartTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan InteractivePoll = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan InteractiveExitGrace = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan InteractiveRunPoll = TimeSpan.FromSeconds(2);

    // ITimer rejects longer intervals.
    private static readonly TimeSpan _MaxTimerInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private sealed partial class InteractiveChild : IClaudeRelayChild
    {
        private readonly ITimer _idleTimer;
        private readonly Lock _lock = new();
        private readonly Repl _repl;
        private readonly ExternalRunRequest _request;
        private int _earlierMessages;
        private InteractivePaste? _pending;
        private bool _released;
        private InteractiveRun? _run;
        private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _token;
        private bool _typedTurn;

        public InteractiveChild(
            Repl repl,
            ChildScope scope,
            string agentId,
            string? claudeSessionId,
            string description,
            string jsonLabel,
            string started,
            AgentMode mode,
            ChatRoom room,
            ExternalRunRequest request)
        {
            _repl = repl;
            Scope = scope;
            AgentId = agentId;
            ClaudeSessionId = claudeSessionId;
            Description = description;
            JsonLabel = jsonLabel;
            Started = started;
            Mode = mode;
            Room = room;
            _request = request;
            Buffer = "codeninja-" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + agentId;
            using (ExecutionContext.SuppressFlow())
            {
                _idleTimer = repl._interactiveTime.CreateTimer(_ => OnIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            _token = IsAgy ? repl.InteractiveRelay.RegisterHandler(AnswerAgyAsync) : repl.InteractiveRelay.Register(this);
        }

        public ChildScope Scope { get; }
        public string AgentId { get; }
        private string? ClaudeSessionId { get; }
        private bool IsAgy => _request.Runner == ExternalRunner.Agy;
        public string WakeText => IsAgy ? AgyWakePrompt : WakePrompt;
        private string DialogLeft => IsAgy ? "answer Antigravity CLI's dialog in its pane" : ClaudeDialogLeft;
        private StartupDialogPoint DialogPoint => IsAgy ? _repl._agyDialogPoint : _repl._claudeDialogPoint;
        private StartupDialog? Dialog(string? screen) => IsAgy ? AgyDialogScreen.Parse(screen) : ClaudeDialogScreen.Parse(screen);

        private string DialogNotice(TmuxInteractivePane pane, bool parsedStartup = false, bool missingCapture = false)
        {
            if (Panes is not HerdrCorePanes) return DialogLeft;

            // Core constructs the child handle only after validating its local terminal ID.
            var runner = IsAgy ? "Antigravity CLI" : "Claude Code";
            var action = missingCapture ? $"check {runner} in" : $"answer {runner}'s dialog in";
            var notice = $"{action} Core terminal {pane.Id} (Herdr App → Agents, or hc attach {pane.Id} on the same Core).";
            return parsedStartup && _repl._decisions.CanAsk(DialogPoint) ? notice + " Jev can't safely answer on Core." : notice;
        }

        public string Description { get; }

        public string JsonLabel { get; }
        public string Started { get; }

        public AgentMode Mode { get; }
        public ChatRoom Room { get; }

        // Hooks must never wait for this gate: a run can hold it while waiting for a hook.
        public SemaphoreSlim Gate { get; } = new(1, 1);

        private string Buffer { get; }
        private TmuxInteractivePane? Pane { get; set; }

        private IInteractivePanes Panes => _repl.InteractivePanes!;

        public void Joined(int earlierMessages)
        {
            lock (_lock)
            {
                _earlierMessages = earlierMessages;
            }

            Room.Scheduler.GuardInteractiveWakes(AgentId, WakeBlocker, ReportBlockedWake);
        }

        // The CLI's grants are fixed at launch. Mode reflects the operator's selection even before the next BeginTurn.
        private string? WakeBlocker()
        {
            if (_request.FullAutonomy && _repl.Mode != AgentMode.Edit)
            {
                return "the child still has edit access";
            }

            var current = _repl.Gate.AdditionalDirectories;
            return _request.AdditionalDirectories?.Any(path => !current.Contains(path, StringComparer.Ordinal)) == true
                ? "an additional directory was removed"
                : null;
        }

        private void ReportBlockedWake(long messageId, string reason)
        {
            _repl.ChildStatus(Scope.Child.SessionId, $"chat wake blocked: {reason}; start a fresh ask-mode reviewer instead");
            _repl.LogChat("wakeBlocked", AgentId, messageId, reason);
        }

        public async Task<string?> StartAsync(bool resume, CancellationToken cancellationToken)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _started = started;
                if (IsAgy)
                {
                    _agySubmission = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            var ready = false;
            try
            {
                var error = await OpenPaneAsync(resume, started, cancellationToken);
                ready = error is null;

                return error;
            }
            finally
            {
                // A failed reopen doesn't abandon the child. Release any racing PreInvocation before a retry.
                if (!ready)
                {
                    Interlocked.Exchange(ref _agySubmission, null)?.TrySetCanceled(cancellationToken);
                }
            }
        }

        private async Task<string?> OpenPaneAsync(bool resume, TaskCompletionSource started, CancellationToken cancellationToken)
        {
            IReadOnlyList<string> arguments;
            if (IsAgy)
            {
                try
                {
                    _agyFolder ??= AgyHooks.CreateFolder(Panes.OwnCommand, _repl.InteractiveRelay.SocketPath, _token!);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    return "error: child failed: cannot prepare agy hooks: " + DisplayText.OneLine(ex.Message);
                }

                // Don't advance the chat cursor or put unread messages in argv. Deliver them through PreInvocation once ready.
                var request = resume ? _request with { ResumeId = _agyConversation, Prompt = WakeText } : _request;
                arguments = ExternalRunner.InteractiveAgyArguments(request, _agyFolder);
            }
            else
            {
                var settings = ClaudeHookSettings.Build(Panes.OwnCommand, _repl.InteractiveRelay.SocketPath, _token!, ExternalRunner.LeavesOutBash(_request.Tools));
                arguments = ExternalRunner.InteractiveClaudeArguments(_request, ClaudeSessionId!, resume, settings);
            }

            // Core assigns the new terminal its own HC identity and resume token. Strip only
            // legacy Herdr variables there; other backends must not inherit any parent identity.
            var core = Panes is HerdrCorePanes;
            var strip = HerdrSettings.PaneVariables.Where(variable => !core || variable.StartsWith("HERDR_", StringComparison.Ordinal));
            List<string> command =
            [
                core ? "/usr/bin/env" : "env", .. strip.SelectMany(variable => new[] { "-u", variable }),
                _request.Executable, .. arguments
            ];

            var title = $"Agent {ChildLabel(Scope.Child.SessionId)}: {DisplayText.Safe(Description)}";
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _repl._lifetime.Token);
            var group = core ? _repl.HerdrAgentGroup(Scope) : null;
            var requestPane = new TmuxInteractiveRequest(title, _repl._projectRoot, command, group is null ? null : $"{group}:{AgentId}");
            var opening = await Panes.OpenInteractiveAsync(requestPane, linked.Token);
            _repl.LogInteractiveFailures(opening.Failures);
            if (opening.Pane is not { } pane)
            {
                var backend = Panes switch { HerdrPanes => "Herdr", HerdrCorePanes => "Herdr Core", _ => "tmux" };
                return Canceled(cancellationToken) ?? $"error: child failed: cannot open a {backend} pane for {_request.Runner}";
            }

            lock (_lock)
            {
                Pane = pane;
            }

            var outcome = await WaitForStartAsync(pane, started, cancellationToken);
            if (outcome == InteractiveStart.Started)
            {
                return null;
            }

            await ClosePaneAsync(pane, outcome == InteractiveStart.Gone ? TmuxPaneState.Gone : TmuxPaneState.Alive);

            return outcome == InteractiveStart.Canceled ? Canceled(cancellationToken) ?? "error: canceled" : IsAgy ? "error: child failed: agy did not start" : ClaudeDidNotStart;
        }

        // A manual turn may have consumed the triggering mention while unrelated posts remain unread.
        // Check without advancing the cursor, especially before reopening Agy with its automatic -i submission.
        public string? SkipWake(long messageId, long? operatorMentionId)
        {
            if (Room.Chat.UnreadMention(AgentId, messageId) is null && (operatorMentionId is not { } id || Room.Chat.HasPostedAfter(AgentId, id)))
            {
                Scope.Outcome = "completed";
                return string.Empty;
            }

            if (WakeBlocker() is { } reason)
            {
                ReportBlockedWake(messageId, reason);
                return "error: chat wake blocked: " + reason;
            }

            return null;
        }

        private async Task<string?> EnsureOpenAsync(long messageId, long? operatorMentionId, CancellationToken cancellationToken)
        {
            TmuxInteractivePane? pane;
            lock (_lock)
            {
                if (_released)
                {
                    return "error: child failed: its session has ended";
                }

                pane = Pane;
            }

            if (pane is not null)
            {
                var state = await Panes.PaneStateAsync(pane, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                switch (state)
                {
                    case TmuxPaneState.Alive:
                        return null;
                    case null:
                        return Canceled(cancellationToken) ?? $"error: child failed: no input prompt in the {_request.Runner} pane";
                    default:
                        // The user may have typed /exit without closing the pane.
                        if (!await ClosePaneAsync(pane, state.Value)) return $"error: child failed: cannot verify {_request.Runner}'s pane";
                        Room.SetClosed(AgentId, true);

                        break;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (SkipWake(messageId, operatorMentionId) is { } skipped)
            {
                return skipped;
            }

            if (await StartAsync(resume: true, cancellationToken) is { } error)
            {
                return error;
            }

            Room.SetClosed(AgentId, false);

            return null;
        }

        // Gate serializes runs, not hooks. Check for a typed turn and attach the stop channel in the same
        // critical section, after all pane checks and before consuming any unread chat.
        private async Task<string?> ReserveRunAsync(InteractiveRun run, long? messageId, long? operatorMentionId, CancellationToken cancellationToken)
        {
            var kind = messageId is null ? InteractivePaste.Task : InteractivePaste.Wake;
            var time = _repl._interactiveTime;
            var deadline = time.GetUtcNow() + InteractiveStartTimeout;
            string? told = null;
            while (time.GetUtcNow() < deadline)
            {
                if (messageId is { } id && await EnsureOpenAsync(id, operatorMentionId, cancellationToken) is { } error)
                {
                    return error;
                }

                var pane = Pane ?? throw new InvalidOperationException("The interactive child has no pane.");
                // On launch or resume, Agy's -i has already submitted the prompt and its hook awaits our reply.
                var submitting = _agySubmission is not null;
                var screen = submitting ? null : await Panes.CaptureAsync(pane, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var ready = submitting || (IsAgy ? AgyDialogScreen.CanPaste(screen)
                    : Panes is HerdrCorePanes ? screen is not null && !ClaudeDialogScreen.HasFooter(screen)
                    : ClaudeDialogScreen.Parse(screen) is null);
                lock (_lock)
                {
                    if (_released)
                    {
                        return "error: child failed: its session has ended";
                    }

                    if (ready && !_typedTurn)
                    {
                        run.CorePaste = Panes is HerdrCorePanes && !submitting;
                        _run = run;
                        _pending = kind;

                        return null;
                    }
                }

                var status = ready ? $"waiting for the turn in the {_request.Runner} pane to finish"
                    : !IsAgy || AgyDialogScreen.HasFooter(screen) ? DialogNotice(pane, missingCapture: screen is null) : "waiting for Antigravity CLI's input prompt in its pane";
                if (status != told)
                {
                    _repl.ChildStatus(Scope.Child.SessionId, status);
                    told = status;
                }

                await Task.Delay(InteractivePoll, time, cancellationToken);
            }

            return $"error: child failed: no input prompt in the {_request.Runner} pane";
        }

        private async Task<InteractiveStart> WaitForStartAsync(TmuxInteractivePane pane, TaskCompletionSource started, CancellationToken cancellationToken)
        {
            var time = _repl._interactiveTime;
            var deadline = time.GetUtcNow() + InteractiveStartTimeout;
            var asked = new HashSet<string>(StringComparer.Ordinal);
            var unreadTold = false;
            try
            {
                while (!started.Task.IsCompleted)
                {
                    switch (await Panes.PaneStateAsync(pane, cancellationToken))
                    {
                        case TmuxPaneState.Alive:
                            break;
                        case null:
                            return cancellationToken.IsCancellationRequested ? InteractiveStart.Canceled : InteractiveStart.Exited;
                        case var state:
                            return started.Task.IsCompleted ? InteractiveStart.Started : state == TmuxPaneState.Gone ? InteractiveStart.Gone : InteractiveStart.Exited;
                    }

                    var screen = started.Task.IsCompleted ? null : await Panes.CaptureAsync(pane, cancellationToken);
                    if (Dialog(screen) is { } dialog)
                    {
                        if (asked.Add(dialog.Key))
                        {
                            // Core cannot condition keys on the dialog still being visible. Queued Enter
                            // can arrive after an operator answered, even if the client disconnected.
                            if (Panes is HerdrCorePanes) _repl.ChildStatus(Scope.Child.SessionId, DialogNotice(pane, parsedStartup: true));
                            else await AnswerDialogAsync(pane, dialog, started.Task, cancellationToken);
                        }
                    }
                    else if (!unreadTold && (IsAgy ? AgyDialogScreen.HasFooter(screen) : ClaudeDialogScreen.HasFooter(screen)))
                    {
                        // A dialog CodeNinja cannot read is the user's to answer.
                        unreadTold = true;
                        _repl.ChildStatus(Scope.Child.SessionId, DialogNotice(pane));
                    }

                    var remaining = deadline - time.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                    {
                        return started.Task.IsCompleted ? InteractiveStart.Started : InteractiveStart.TimedOut;
                    }

                    await Task.WhenAny(started.Task, Task.Delay(remaining < InteractivePoll ? remaining : InteractivePoll, time, cancellationToken));
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return InteractiveStart.Started;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return InteractiveStart.Canceled;
            }
        }

        private async Task AnswerDialogAsync(TmuxInteractivePane pane, StartupDialog dialog, Task started, CancellationToken cancellationToken)
        {
            var input = new StartupDialogInput(dialog.Screen, dialog.Options, Description, Mode.ToWire());
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var deciding = _repl._decisions.RunAsync(DialogPoint, input, pending.Token);
            if (IsAgy && await Task.WhenAny(started, deciding) == started)
            {
                // The user answered first. Let PreInvocation proceed before its hook times out.
                await pending.CancelAsync();
                return;
            }

            var decision = await deciding;
            var option = decision.Value is { } label ? IndexOf(dialog.Options, label) : -1;
            if (option < 0)
            {
                _repl.ChildStatus(Scope.Child.SessionId, DialogLeft);

                return;
            }

            if (IsAgy)
            {
                // The user might have answered or moved the selection while Jev was running.
                var current = Dialog(await Panes.CaptureAsync(pane, cancellationToken));
                if (current is null || current.Key != dialog.Key || started.IsCompleted)
                {
                    return;
                }

                dialog = current;
            }

            if (await Panes.SendKeysAsync(pane, dialog.KeysFor(option), cancellationToken) is { } failure)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _repl.LogInteractiveFailures([failure]);
                _repl.ChildStatus(Scope.Child.SessionId, DialogLeft);
            }
        }

        private static int IndexOf(IReadOnlyList<string> options, string label)
        {
            for (var i = 0; i < options.Count; i++)
            {
                if (options[i] == label)
                {
                    return i;
                }
            }

            return -1;
        }

        // Sending /exit during a dialog would confirm the highlighted option with Enter.
        private async Task<bool> ExitPaneAsync()
        {
            TmuxInteractivePane? pane;
            lock (_lock)
            {
                pane = Pane;
            }

            if (pane is null)
            {
                return true;
            }

            using var closing = new CancellationTokenSource();
            // A Core send can wait behind a human draft. Never queue /exit and Enter there,
            // or send Enter when we cannot recognize all of Agy's mid-run dialogs.
            if (Panes is HerdrCorePanes || IsAgy || ClaudeDialogScreen.Parse(await Panes.CaptureAsync(pane, closing.Token)) is not null)
            {
                return await ClosePaneAsync(pane, TmuxPaneState.Alive);
            }

            var failure = await Panes.TypeAsync(pane, "/exit", closing.Token);
            var state = await Panes.PaneStateAsync(pane, closing.Token);
            if (failure is not null && state != TmuxPaneState.Gone)
            {
                _repl.LogInteractiveFailures([failure]);
            }

            var time = _repl._interactiveTime;
            var deadline = time.GetUtcNow() + InteractiveExitGrace;
            while (state == TmuxPaneState.Alive && time.GetUtcNow() < deadline)
            {
                await Task.Delay(InteractivePoll, time, closing.Token);
                state = await Panes.PaneStateAsync(pane, closing.Token);
            }

            return await ClosePaneAsync(pane, state ?? TmuxPaneState.Alive);
        }

        private async Task<bool> ClosePaneAsync(TmuxInteractivePane pane, TmuxPaneState state)
        {
            using var closing = new CancellationTokenSource();
            var failures = await Panes.CloseInteractiveAsync(pane, kill: state != TmuxPaneState.Gone, closing.Token);
            _repl.LogInteractiveFailures(failures);
            // A lost Core connection or an operator changing keep/labels is not an observed
            // exit. Retain the handle so the next mention cannot launch a second copy.
            if (Panes is HerdrCorePanes && failures.Count != 0) return false;

            lock (_lock)
            {
                if (Pane == pane)
                {
                    Pane = null;
                    // A runner that exited during a typed turn won't send a Stop.
                    _typedTurn = false;
                }
            }
            return true;
        }

        private Task<TmuxFailure?> PasteAsync(InteractiveRun run, TmuxInteractivePane pane, string text, CancellationToken cancellationToken)
        {
            var pasted = text.StartsWith('!') || text.StartsWith('/') ? " " + text : text;
            if (Panes is not HerdrCorePanes core) return Panes.PasteAsync(pane, Buffer, pasted, cancellationToken);
            lock (_lock)
            {
                if (_typedTurn) return Task.FromResult<TmuxFailure?>(new TmuxFailure("terminal.send", "a manual turn has started"));
                run.SubmittedText = text;
            }
            return core.SendAsync(pane, pasted, () => OwnsCoreTurn(run), cancellationToken);
        }

        public async Task<string> RunAsync(string text, CancellationToken cancellationToken, long? messageId = null, long? operatorMentionId = null)
        {
            var kind = messageId is null ? InteractivePaste.Task : InteractivePaste.Wake;
            var run = new InteractiveRun();
            InteractiveStop? pendingReply = null;
            try
            {
                if (await ReserveRunAsync(run, messageId, operatorMentionId, cancellationToken) is { } error)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (messageId is not null && error.Length > 0)
                    {
                        _repl.LogChat("reopenFailed", AgentId, messageId, error);
                    }

                    return error;
                }

                var pane = Pane!; // Gate holds the reserved pane through this run.
                _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                string? wake = null;
                if (messageId is { } id)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (SkipWake(id, operatorMentionId) is { } skipped)
                    {
                        return skipped;
                    }

                    wake = Room.TakeWakeDeliveryBlock(AgentId, operatorMentionId);
                    if (wake is null)
                    {
                        Scope.Outcome = "completed";
                        return string.Empty;
                    }

                    if (IsAgy && Room.Chat.UnreadMention(AgentId, id) is { } trigger)
                    {
                        wake = WithAgyWakeExcerpt(wake, trigger);
                    }

                    text += "\n\n" + wake;
                    Room.Scheduler.ConfirmInteractiveWake(AgentId);
                }

                // A Core send can wait behind a human draft. Commit in the matching hook instead,
                // so a manual exchange completed in the meantime stays together in the transcript.
                if (!run.CorePaste) Commit(new UserExchangeUnit(new ChatMessage(ChatRole.User, text)));
                if (Interlocked.Exchange(ref _agySubmission, null) is { } submission)
                {
                    // -i already submitted the task or wake. Resumed conversations retain their original instructions.
                    submission.TrySetResult(kind == InteractivePaste.Task ? _request.SystemPrompt : wake);
                }
                else if (await PasteAsync(run, pane, text, cancellationToken) is { } failure)
                {
                    _repl.LogInteractiveFailures([failure]);
                    cancellationToken.ThrowIfCancellationRequested();
                    return $"error: child failed: cannot paste into {_request.Runner}'s pane: " + DisplayText.OneLine(failure.Error);
                }

                var stop = await NextStopAsync(run, pane, cancellationToken);
                if (stop.Message is null)
                {
                    return await EndedAsync(stop, cancellationToken);
                }

                Commit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, stop.Message)));
                pendingReply = stop;
                var stopHooks = new StopHookLoop<InteractiveStop>
                {
                    Hooks = Scope.Hooks,
                    HookEvent = "SubagentStop",
                    Context = stopHookActive => _repl.SubagentStopContext(Scope, stopHookActive),
                    Settled = current => current.Message is null,
                    ContinueAsync = async (current, stopResult) =>
                    {
                        var reason = ExternalContinuationText(stopResult);
                        Commit(new UserExchangeUnit(new ChatMessage(ChatRole.User, reason)));
                        current.Reply.TrySetResult(IsAgy ? AgyHooks.Decision("continue", reason) : InteractiveRelayProtocol.Block(reason));
                        var next = await NextStopAsync(run, pane, cancellationToken);
                        pendingReply = next;
                        if (next.Message is not null)
                        {
                            Commit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, next.Message)));
                        }

                        return next;
                    }
                };

                var last = await _repl.RunStopHookLoopAsync(stop, stopHooks, cancellationToken);
                if (last.Message is null)
                {
                    return await EndedAsync(last, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                Scope.Outcome = "completed";

                return last.Message;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The runner may still be waiting for the Stop reply even after cancellation.
                Scope.Outcome = "canceled";

                return "error: canceled";
            }
            finally
            {
                // Detach before replying so a subsequent Stop cannot be mistaken for part of this run.
                lock (_lock)
                {
                    _run = null;
                    _pending = null;
                    run.Stops.Writer.TryComplete();
                }

                // Agy -i is already at PreInvocation on reopen. If permissions changed or delivery was canceled,
                // close that new automatic submission before releasing the hook; never touch an existing manual pane.
                try
                {
                    if (_agySubmission is not null && kind == InteractivePaste.Wake && Pane is { } resumed)
                    {
                        if (await ClosePaneAsync(resumed, TmuxPaneState.Alive)) Room.SetClosed(AgentId, true);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _agySubmission, null)?.TrySetCanceled(cancellationToken);
                }
                pendingReply?.Reply.TrySetResult(null);

                // A Stop can arrive during shutdown. Don't leave its hook waiting for a reply.
                while (run.Stops.Reader.TryRead(out var unread))
                {
                    Commit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, unread.Message ?? string.Empty)));
                    unread.Reply.TrySetResult(null);
                }
            }
        }

        private async Task<string> EndedAsync(InteractiveStop stop, CancellationToken cancellationToken)
        {
            if (stop.Failure is { } failure)
            {
                return "error: child failed: " + failure;
            }

            if (stop.Exited)
            {
                TmuxInteractivePane? pane;
                lock (_lock)
                {
                    pane = Pane;
                }

                if (pane is null || await ClosePaneAsync(pane, stop.PaneState)) Room.SetClosed(AgentId, true);

                return $"error: child failed: {_request.Runner} exited";
            }

            return Canceled(cancellationToken) ?? "error: canceled";
        }

        // Waiting on the hook alone can hang if the runner exits or needs the user to answer a dialog.
        private async Task<InteractiveStop> NextStopAsync(InteractiveRun run, TmuxInteractivePane pane, CancellationToken cancellationToken)
        {
            var next = run.Stops.Reader.ReadAsync(cancellationToken).AsTask();
            var submissionDeadline = _repl._interactiveTime.GetUtcNow() + InteractiveStartTimeout;
            var waitingForInput = false;
            try
            {
                while (true)
                {
                    await Task.WhenAny(next, Task.Delay(InteractiveRunPoll, _repl._interactiveTime, cancellationToken));
                    if (next.IsCompletedSuccessfully)
                    {
                        return next.Result;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (run.CorePaste && _repl._interactiveTime.GetUtcNow() >= submissionDeadline)
                    {
                        lock (_lock)
                        {
                            if (_pending is not null) return InteractiveStop.TurnFailed("no matching prompt hook from the Core terminal");
                        }
                    }
                    var state = await Panes.PaneStateAsync(pane, cancellationToken);
                    if (next.IsCompletedSuccessfully)
                    {
                        return next.Result;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (state is null)
                    {
                        return InteractiveStop.TurnFailed($"cannot verify {_request.Runner}'s pane");
                    }
                    if (state != TmuxPaneState.Alive)
                    {
                        return InteractiveStop.RunnerExited(state.Value);
                    }

                    var screen = await Panes.CaptureAsync(pane, cancellationToken);
                    var wasWaiting = waitingForInput;
                    waitingForInput = IsAgy && AgyDialogScreen.HasFooter(screen);
                    if (IsAgy ? waitingForInput && !wasWaiting : Dialog(screen) is { } dialog && run.Dialogs.Add(dialog.Key))
                    {
                        _repl.ChildStatus(Scope.Child.SessionId, DialogNotice(pane));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (Panes is HerdrCorePanes && !OwnsCoreTurn(run)) return InteractiveStop.Canceled;
                using var escape = new CancellationTokenSource();
                if (await Panes.SendKeysAsync(pane, ["Escape"], escape.Token) is { } failure)
                {
                    _repl.LogInteractiveFailures([failure]);
                }

                return InteractiveStop.Canceled;
            }
        }

        private string? Canceled(CancellationToken cancellationToken)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            Scope.Outcome = "canceled";

            return "error: canceled";
        }

        private void Commit(ExchangeUnit unit)
        {
            lock (_lock)
            {
                Scope.Child.CommitUnit(unit);
            }
        }

        public void ArmIdle()
        {
            lock (_lock)
            {
                if (_released || Pane is null)
                {
                    return;
                }

                var agents = _repl._settings.Agents;
                InteractiveRunnerSettings? settings = IsAgy ? agents?.Agy : agents?.Claude;
                var idle = TimeSpan.FromMinutes(settings?.EffectiveIdleMinutes ?? InteractiveRunnerSettings.DefaultIdleMinutes);
                _idleTimer.Change(idle < _MaxTimerInterval ? idle : _MaxTimerInterval, Timeout.InfiniteTimeSpan);
            }
        }

        // A turn typed directly into the pane doesn't hold Gate. Its Stop hook restarts the timer.
        private void OnIdle()
        {
            _ = Task.Run(async () =>
            {
                using var rootScope = _repl._logger.BeginScope(_repl._logContext);
                if (!await Gate.WaitAsync(0))
                {
                    // A run or a transition holds it; its end starts the timer again.
                    return;
                }

                try
                {
                    lock (_lock)
                    {
                        if (_released || _run is not null || _typedTurn || Pane is null)
                        {
                            return;
                        }
                    }

                    if (!await ExitPaneAsync()) return;
                    Room.SetClosed(AgentId, true);
                    _repl.LogChat("closed", AgentId, null, $"idle for agents.{_request.Runner}.idleMinutes");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _repl.LogChat("closed", AgentId, null, "failed: " + DisplayText.OneLine(ex.Message));
                }
                finally
                {
                    Gate.Release();
                }
            });
        }

        public async Task CloseAsync()
        {
            using var rootScope = _repl._logger.BeginScope(_repl._logContext);
            lock (_lock)
            {
                _released = true;
            }

            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            using var waiting = new CancellationTokenSource();
            await Gate.WaitAsync(waiting.Token);
            try
            {
                await ExitPaneAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _repl.LogChat("closed", AgentId, null, "failed: " + DisplayText.OneLine(ex.Message));
            }
            finally
            {
                Gate.Release();
                Abandon();
                Scope.Dispose();
            }
        }

        // Failed startup already closed the pane. The caller still owns the child scope.
        public void Abandon()
        {
            lock (_lock)
            {
                _released = true;
            }

            _idleTimer.Dispose();
            if (Panes is HerdrCorePanes core && Pane is { } pane) core.Forget(pane);
            Interlocked.Exchange(ref _agySubmission, null)?.TrySetCanceled();
            if (Interlocked.Exchange(ref _agyFolder, null) is { } folder)
            {
                PrivateRuntimeFolder.TryDelete(folder);
            }

            if (Interlocked.Exchange(ref _token, null) is { } token)
            {
                _repl.UnregisterInteractiveChild(token);
            }
        }
    }

    private sealed class InteractiveRun
    {
        public Channel<InteractiveStop> Stops { get; } = Channel.CreateUnbounded<InteractiveStop>(new UnboundedChannelOptions { SingleReader = true });

        // Protected by InteractiveChild._lock. Agy's initial -i is already at its hook, not a Core paste.
        public bool CorePaste { get; set; }
        public string? SubmittedText { get; set; }

        /// <summary>Touched only by the run's own flow.</summary>
        public HashSet<string> Dialogs { get; } = new(StringComparer.Ordinal);
    }

    private sealed class InteractiveStop(string? message, bool exited = false, TmuxPaneState paneState = TmuxPaneState.Alive, string? failure = null)
    {
        public string? Message { get; } = message;

        public bool Exited { get; } = exited;

        public TmuxPaneState PaneState { get; } = paneState;

        public string? Failure { get; } = failure;

        public TaskCompletionSource<string?> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static InteractiveStop Canceled => new(null);

        public static InteractiveStop RunnerExited(TmuxPaneState state)
        {
            return new InteractiveStop(null, exited: true, state);
        }

        public static InteractiveStop TurnFailed(string failure)
        {
            return new InteractiveStop(null, failure: failure);
        }
    }

    private enum InteractiveStart
    {
        Started,
        Exited,
        Gone,
        TimedOut,
        Canceled
    }
}
