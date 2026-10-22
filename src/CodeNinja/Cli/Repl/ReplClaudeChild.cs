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
    /// <summary>How long a claude child may take to report <c>SessionStart</c>, its dialogs included.</summary>
    internal static readonly TimeSpan ClaudeStartTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How often a starting claude child's pane is read, for a dialog, and an exiting one's is looked for.</summary>
    internal static readonly TimeSpan ClaudePoll = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a claude child's pane may stay after <c>/exit</c> before it is killed.</summary>
    internal static readonly TimeSpan ClaudeExitGrace = TimeSpan.FromSeconds(5);

    /// <summary>How often a running claude child's pane is checked for a <c>claude</c> that exited or a dialog.</summary>
    internal static readonly TimeSpan ClaudeRunPoll = TimeSpan.FromSeconds(2);

    /// <summary>The longest interval an <see cref="ITimer" /> accepts, which a longer idle time is cut to.</summary>
    private static readonly TimeSpan _MaxTimerInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>
    ///     One interactive claude child from its first run to its release: its scope (file, hooks, counts), its pane, the run
    ///     in progress, and its relay hooks (<see cref="IClaudeRelayChild" />). A run pastes a prompt and ends at the next
    ///     <c>Stop</c>; a turn the user types into the pane is no run, and is recorded as it happens. <see cref="Gate" />
    ///     orders the runs and the pane's opening and closing; the hooks never wait for it.
    /// </summary>
    private sealed partial class ClaudeChild : IClaudeRelayChild
    {
        private readonly ITimer _idleTimer;
        private readonly Lock _lock = new();
        private readonly Repl _repl;
        private readonly ExternalRunRequest _request;
        private int _earlierMessages;
        private ClaudePaste? _pending;
        private bool _released;
        private ClaudeRun? _run;
        private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _token;
        private bool _typedTurn;

        public ClaudeChild(
            Repl repl,
            ChildScope scope,
            string agentId,
            string claudeSessionId,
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
                _idleTimer = repl._claudeTime.CreateTimer(_ => OnIdle(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            _token = repl.ClaudeRelay.Register(this);
        }

        public ChildScope Scope { get; }
        public string AgentId { get; }
        public string ClaudeSessionId { get; }
        public string Description { get; }

        /// <summary>The profile or runner its <c>subagentStart</c> events name.</summary>
        public string JsonLabel { get; }

        /// <summary>What its start line names it by, such as <c>profile 'claude'</c>.</summary>
        public string Started { get; }

        public AgentMode Mode { get; }
        public ChatRoom Room { get; }

        /// <summary>Held by a run, and by an opening or closing of the pane.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>The tmux buffer its pastes go through.</summary>
        private string Buffer { get; }

        /// <summary>Its pane; null while it is closed.</summary>
        private TmuxClaudePane? Pane { get; set; }

        private TmuxPanes Tmux => _repl._tmuxPanes!;

        /// <summary>It became a member of the chat, which then held <paramref name="earlierMessages" /> messages.</summary>
        public void Joined(int earlierMessages)
        {
            lock (_lock)
            {
                _earlierMessages = earlierMessages;
            }
        }

        // ----- The pane -----

        /// <summary>
        ///     Opens its pane (<c>--session-id</c>, or <c>--resume</c> when <paramref name="resume" />) and waits for
        ///     <c>SessionStart</c>, answering dialogs on the way. Null once <c>claude</c> has started; otherwise the run's
        ///     <c>error:</c> result, with the pane killed.
        /// </summary>
        public async Task<string?> StartAsync(bool resume, CancellationToken cancellationToken)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _started = started;
            }

            var settings = ClaudeHookSettings.Build(Tmux.OwnCommand, _repl.ClaudeRelay.SocketPath, _token!, ExternalRunner.LeavesOutBash(_request.Tools));
            List<string> command =
            [
                "env", .. HerdrSettings.PaneVariables.SelectMany(variable => new[] { "-u", variable }),
                _request.Executable, .. ExternalRunner.InteractiveClaudeArguments(_request, ClaudeSessionId, resume, settings)
            ];

            var title = $"Agent {ChildLabel(Scope.Child.SessionId)}: {DisplayText.Safe(Description)}";
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _repl._lifetime.Token);
            var opening = await Tmux.OpenClaudeAsync(new TmuxClaudeRequest(title, _repl._projectRoot, command), linked.Token);
            _repl.LogTmuxFailures(opening.Failures);
            if (opening.Pane is not { } pane)
            {
                return Canceled(cancellationToken) ?? "error: child failed: cannot open a tmux pane for claude";
            }

            lock (_lock)
            {
                Pane = pane;
            }

            var outcome = await WaitForStartAsync(pane, started, cancellationToken);
            if (outcome == ClaudeStart.Started)
            {
                return null;
            }

            await ClosePaneAsync(pane, outcome == ClaudeStart.Gone ? TmuxPaneState.Gone : TmuxPaneState.Alive);

            return outcome == ClaudeStart.Canceled ? Canceled(cancellationToken) ?? "error: canceled" : ClaudeDidNotStart;
        }

        /// <summary>
        ///     A wake run's start: null when its pane is open and <c>claude</c> runs in it; else the pane is reopened with
        ///     <c>--resume</c> (the member open again once <c>claude</c> has started), or the <c>error:</c> result says why not.
        /// </summary>
        public async Task<string?> EnsureOpenAsync(CancellationToken cancellationToken)
        {
            TmuxClaudePane? pane;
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
                switch (await Tmux.PaneStateAsync(pane, cancellationToken))
                {
                    case TmuxPaneState.Alive:
                        return null;
                    case null:
                        return Canceled(cancellationToken) ?? "error: canceled";
                    case var state:
                        // claude exited in its pane (an /exit typed there): the member is closed until it is reopened.
                        await ClosePaneAsync(pane, state.Value);
                        Room.SetClosed(AgentId, true);

                        break;
                }
            }

            if (await StartAsync(resume: true, cancellationToken) is { } error)
            {
                return error;
            }

            Room.SetClosed(AgentId, false);

            return null;
        }

        /// <summary>
        ///     Waits for <c>SessionStart</c> on <paramref name="started" />, reading the pane every
        ///     <see cref="ClaudePoll" />: each new dialog on it is asked of <c>claude.dialog</c> once. It ends when
        ///     <c>claude</c> has started, its pane's process has exited (dead, or the pane gone), <see cref="ClaudeStartTimeout" />
        ///     has passed, or it is canceled.
        /// </summary>
        private async Task<ClaudeStart> WaitForStartAsync(TmuxClaudePane pane, TaskCompletionSource started, CancellationToken cancellationToken)
        {
            var time = _repl._claudeTime;
            var deadline = time.GetUtcNow() + ClaudeStartTimeout;
            var asked = new HashSet<string>(StringComparer.Ordinal);
            var unreadTold = false;
            try
            {
                while (!started.Task.IsCompleted)
                {
                    switch (await Tmux.PaneStateAsync(pane, cancellationToken))
                    {
                        case TmuxPaneState.Alive:
                            break;
                        case null:
                            return ClaudeStart.Canceled;
                        case var state:
                            return started.Task.IsCompleted ? ClaudeStart.Started : state == TmuxPaneState.Gone ? ClaudeStart.Gone : ClaudeStart.Exited;
                    }

                    var screen = started.Task.IsCompleted ? null : await Tmux.CaptureAsync(pane, cancellationToken);
                    if (ClaudeDialogScreen.Parse(screen) is { } dialog)
                    {
                        if (asked.Add(dialog.Key))
                        {
                            await AnswerDialogAsync(pane, dialog, cancellationToken);
                        }
                    }
                    else if (!unreadTold && ClaudeDialogScreen.HasFooter(screen))
                    {
                        // A dialog CodeNinja cannot read is the user's to answer.
                        unreadTold = true;
                        _repl.ChildStatus(Scope.Child.SessionId, ClaudeDialogLeft);
                    }

                    var remaining = deadline - time.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                    {
                        return started.Task.IsCompleted ? ClaudeStart.Started : ClaudeStart.TimedOut;
                    }

                    await Task.WhenAny(started.Task, Task.Delay(remaining < ClaudePoll ? remaining : ClaudePoll, time, cancellationToken));
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return ClaudeStart.Started;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ClaudeStart.Canceled;
            }
        }

        /// <summary>
        ///     Asks <c>claude.dialog</c> which of <paramref name="dialog" />'s options to take: a confident pick is typed as
        ///     <c>Up</c>/<c>Down</c> to it, then <c>Enter</c>; otherwise, or when the keys cannot be sent, the dialog is left
        ///     to the user, with one status line.
        /// </summary>
        private async Task AnswerDialogAsync(TmuxClaudePane pane, ClaudeDialog dialog, CancellationToken cancellationToken)
        {
            var input = new ClaudeDialogInput(dialog.Screen, dialog.Options, Description, Mode.ToWire());
            var decision = await _repl._decisions.RunAsync(_repl._claudeDialogPoint, input, cancellationToken);
            var option = decision.Value is { } label ? IndexOf(dialog.Options, label) : -1;
            if (option < 0)
            {
                _repl.ChildStatus(Scope.Child.SessionId, ClaudeDialogLeft);

                return;
            }

            if (await Tmux.SendKeysAsync(pane, dialog.KeysFor(option), cancellationToken) is { } failure)
            {
                _repl.LogTmuxFailures([failure]);
                _repl.ChildStatus(Scope.Child.SessionId, ClaudeDialogLeft);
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

        /// <summary>
        ///     Closes its pane for good or until a mention reopens it: <c>/exit</c> typed, then <c>kill-pane</c> when the pane
        ///     is still there after <see cref="ClaudeExitGrace" />; a pane that shows a dialog, whose highlighted option the
        ///     <c>Enter</c> would confirm, is killed at once. Its tmux commands run under a token of their own.
        /// </summary>
        private async Task ExitPaneAsync()
        {
            TmuxClaudePane? pane;
            lock (_lock)
            {
                pane = Pane;
            }

            if (pane is null)
            {
                return;
            }

            using var closing = new CancellationTokenSource();
            if (ClaudeDialogScreen.Parse(await Tmux.CaptureAsync(pane, closing.Token)) is not null)
            {
                await ClosePaneAsync(pane, TmuxPaneState.Alive);

                return;
            }

            var failure = await Tmux.TypeAsync(pane, "/exit", closing.Token);
            var state = await Tmux.PaneStateAsync(pane, closing.Token);
            if (failure is not null && state != TmuxPaneState.Gone)
            {
                _repl.LogTmuxFailures([failure]);
            }

            var time = _repl._claudeTime;
            var deadline = time.GetUtcNow() + ClaudeExitGrace;
            while (state == TmuxPaneState.Alive && time.GetUtcNow() < deadline)
            {
                await Task.Delay(ClaudePoll, time, closing.Token);
                state = await Tmux.PaneStateAsync(pane, closing.Token);
            }

            await ClosePaneAsync(pane, state ?? TmuxPaneState.Alive);
        }

        /// <summary>
        ///     Takes <paramref name="pane" /> out of the layout, killed first unless it is <paramref name="state" />
        ///     <see cref="TmuxPaneState.Gone" /> already; it is closed from now on.
        /// </summary>
        private async Task ClosePaneAsync(TmuxClaudePane pane, TmuxPaneState state)
        {
            lock (_lock)
            {
                if (Pane == pane)
                {
                    Pane = null;
                }
            }

            using var closing = new CancellationTokenSource();
            _repl.LogTmuxFailures(await Tmux.CloseClaudeAsync(pane, kill: state != TmuxPaneState.Gone, closing.Token));
        }

        // ----- Runs -----

        /// <summary>
        ///     One run: <paramref name="text" /> committed as the child's user message and pasted into its pane, the answer
        ///     of the next <c>Stop</c> committed as its assistant message, then its <c>SubagentStop</c> hooks: a block is the
        ///     reply to that <c>Stop</c> (<c>{"decision":"block","reason":…}</c>, the reason committed as a user message) and
        ///     the next <c>Stop</c> answers, at most <c>hooks.maxStopContinuations</c> times. The answer, or an <c>error:</c>
        ///     line: a cancellation sends <c>Escape</c> and waits for no <c>Stop</c>; a <c>claude</c> that exited closes the member.
        ///     While the pane shows a dialog nothing is pasted, so the paste's <c>Enter</c> cannot confirm it; a text that
        ///     starts with <c>!</c> (a shell command in Claude Code) or <c>/</c> (a slash command) is pasted after one space,
        ///     which makes it a plain prompt.
        /// </summary>
        public async Task<string> RunAsync(string text, ClaudePaste kind, CancellationToken cancellationToken)
        {
            TmuxClaudePane pane;
            var run = new ClaudeRun();
            lock (_lock)
            {
                pane = Pane ?? throw new InvalidOperationException("The claude child has no pane.");
                _run = run;
                _pending = kind;
            }

            _idleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ClaudeStop? pendingReply = null;
            try
            {
                Commit(new UserExchangeUnit(new ChatMessage(ChatRole.User, text)));
                await WaitWhileDialogAsync(pane, cancellationToken);
                var pasted = text.StartsWith('!') || text.StartsWith('/') ? " " + text : text;
                if (await Tmux.PasteAsync(pane, Buffer, pasted, cancellationToken) is { } failure)
                {
                    if (Canceled(cancellationToken) is { } canceled)
                    {
                        return canceled;
                    }

                    _repl.LogTmuxFailures([failure]);

                    return "error: child failed: cannot paste into claude's pane: " + DisplayText.OneLine(failure.Error);
                }

                var stop = await NextStopAsync(run, pane, cancellationToken);
                if (stop.Message is null)
                {
                    return await EndedAsync(stop, cancellationToken);
                }

                Commit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, stop.Message)));
                pendingReply = stop;
                var stopHooks = new StopHookLoop<ClaudeStop>
                {
                    Hooks = Scope.Hooks,
                    HookEvent = "SubagentStop",
                    Context = stopHookActive => _repl.SubagentStopContext(Scope, stopHookActive),
                    Settled = current => current.Message is null,
                    ContinueAsync = async (current, stopResult) =>
                    {
                        var reason = ExternalContinuationText(stopResult);
                        Commit(new UserExchangeUnit(new ChatMessage(ChatRole.User, reason)));
                        current.Reply.TrySetResult(ClaudeRelayProtocol.Block(reason));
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
                // Canceled while a dialog waited, or while the SubagentStop hooks ran: claude waits for the Stop reply,
                // which ends its turn.
                Scope.Outcome = "canceled";

                return "error: canceled";
            }
            finally
            {
                // The run ends before its last Stop is answered: a Stop that comes after that reply ends no run.
                lock (_lock)
                {
                    _run = null;
                    _pending = null;
                    run.Stops.Writer.TryComplete();
                }

                pendingReply?.Reply.TrySetResult(null);

                // A Stop that came while the run ended gets no block; its answer is recorded like a typed turn's.
                while (run.Stops.Reader.TryRead(out var unread))
                {
                    Commit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, unread.Message ?? string.Empty)));
                    unread.Reply.TrySetResult(null);
                }
            }
        }

        /// <summary>The result of a run that got no answer: canceled (<c>Escape</c> sent), <c>claude</c> exited, or its turn failed.</summary>
        private async Task<string> EndedAsync(ClaudeStop stop, CancellationToken cancellationToken)
        {
            if (stop.Failure is { } failure)
            {
                return "error: child failed: " + failure;
            }

            if (stop.Exited)
            {
                TmuxClaudePane? pane;
                lock (_lock)
                {
                    pane = Pane;
                }

                if (pane is not null)
                {
                    await ClosePaneAsync(pane, stop.PaneState);
                }

                Room.SetClosed(AgentId, true);

                return "error: child failed: claude exited";
            }

            return Canceled(cancellationToken) ?? "error: canceled";
        }

        /// <summary>
        ///     The run's next <c>Stop</c>. Its pane is checked every <see cref="ClaudeRunPoll" />: a <c>claude</c> that
        ///     exited ends the wait (<see cref="ClaudeStop.Exited" />), and a dialog, such as a permission question, writes
        ///     the status line that leaves it to the user, once per dialog. A cancellation sends <c>Escape</c> to the pane,
        ///     under a token of its own, and ends it with no answer.
        /// </summary>
        private async Task<ClaudeStop> NextStopAsync(ClaudeRun run, TmuxClaudePane pane, CancellationToken cancellationToken)
        {
            var next = run.Stops.Reader.ReadAsync(cancellationToken).AsTask();
            try
            {
                while (true)
                {
                    await Task.WhenAny(next, Task.Delay(ClaudeRunPoll, _repl._claudeTime, cancellationToken));
                    if (next.IsCompletedSuccessfully)
                    {
                        return next.Result;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (await Tmux.PaneStateAsync(pane, cancellationToken) is { } state and not TmuxPaneState.Alive)
                    {
                        return ClaudeStop.ClaudeExited(state);
                    }

                    if (ClaudeDialogScreen.Parse(await Tmux.CaptureAsync(pane, cancellationToken)) is { } dialog && run.Dialogs.Add(dialog.Key))
                    {
                        _repl.ChildStatus(Scope.Child.SessionId, ClaudeDialogLeft);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                using var escape = new CancellationTokenSource();
                if (await Tmux.SendKeysAsync(pane, ["Escape"], escape.Token) is { } failure)
                {
                    _repl.LogTmuxFailures([failure]);
                }

                return ClaudeStop.Canceled;
            }
        }

        /// <summary>
        ///     Returns once the pane shows no dialog, reading it every <see cref="ClaudePoll" />; a dialog writes the status
        ///     line that leaves it to the user, once. A cancellation throws <see cref="OperationCanceledException" />.
        /// </summary>
        private async Task WaitWhileDialogAsync(TmuxClaudePane pane, CancellationToken cancellationToken)
        {
            var told = false;
            while (ClaudeDialogScreen.Parse(await Tmux.CaptureAsync(pane, cancellationToken)) is not null)
            {
                if (!told)
                {
                    told = true;
                    _repl.ChildStatus(Scope.Child.SessionId, ClaudeDialogLeft);
                }

                await Task.Delay(ClaudePoll, _repl._claudeTime, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        /// <summary>The canceled result when <paramref name="cancellationToken" /> was canceled, the outcome set; else null.</summary>
        private string? Canceled(CancellationToken cancellationToken)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            Scope.Outcome = "canceled";

            return "error: canceled";
        }

        /// <summary>Commits <paramref name="unit" /> to the child's transcript, one unit at a time.</summary>
        private void Commit(ExchangeUnit unit)
        {
            lock (_lock)
            {
                Scope.Child.CommitUnit(unit);
            }
        }

        // ----- Idle and the end -----

        /// <summary>Starts the idle timer again: <c>agents.claude.idleMinutes</c> from now, unless it is released or closed.</summary>
        public void ArmIdle()
        {
            lock (_lock)
            {
                if (_released || Pane is null)
                {
                    return;
                }

                var idle = TimeSpan.FromMinutes(_repl._settings.Agents?.Claude?.EffectiveIdleMinutes ?? ClaudeRunnerSettings.DefaultIdleMinutes);
                _idleTimer.Change(idle < _MaxTimerInterval ? idle : _MaxTimerInterval, Timeout.InfiniteTimeSpan);
            }
        }

        /// <summary>
        ///     The idle timer fired: unless a run holds the gate or a turn the user typed is in progress (its <c>Stop</c> starts
        ///     the timer again), the pane is closed, and the member shows as closed.
        /// </summary>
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

                    await ExitPaneAsync();
                    Room.SetClosed(AgentId, true);
                    _repl.LogChat("closed", AgentId, null, "idle for agents.claude.idleMinutes");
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

        /// <summary>
        ///     The end of its session: no more idle closes, its pane gets <c>/exit</c> and <c>kill-pane</c> after 5 s when
        ///     still there, then its token and its file are released.
        /// </summary>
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

        /// <summary>
        ///     Releases what it holds beyond its scope, which its owner disposes: its relay token and its idle timer. A child
        ///     that never joined the chat has no pane left (its start killed it).
        /// </summary>
        public void Abandon()
        {
            lock (_lock)
            {
                _released = true;
            }

            _idleTimer.Dispose();
            if (Interlocked.Exchange(ref _token, null) is { } token)
            {
                _repl.UnregisterClaude(token);
            }
        }
    }

    /// <summary>One run's <c>Stop</c> calls, in order, and the keys of the dialogs its status lines have named.</summary>
    private sealed class ClaudeRun
    {
        public Channel<ClaudeStop> Stops { get; } = Channel.CreateUnbounded<ClaudeStop>(new UnboundedChannelOptions { SingleReader = true });

        /// <summary>Touched only by the run's own flow.</summary>
        public HashSet<string> Dialogs { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    ///     One <c>Stop</c> of a run: its answer (null for none: the run was canceled, <c>claude</c> exited, its pane then
    ///     <see cref="PaneState" />, or the turn failed, as <see cref="Failure" /> says) and the reply the hook waits for.
    /// </summary>
    private sealed class ClaudeStop(string? message, bool exited = false, TmuxPaneState paneState = TmuxPaneState.Alive, string? failure = null)
    {
        public string? Message { get; } = message;

        public bool Exited { get; } = exited;

        public TmuxPaneState PaneState { get; } = paneState;

        /// <summary>Why the turn failed (a <c>StopFailure</c>): its error and last message, on one line; null otherwise.</summary>
        public string? Failure { get; } = failure;

        public TaskCompletionSource<string?> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>No answer: the run was canceled.</summary>
        public static ClaudeStop Canceled => new(null);

        /// <summary>No answer: <c>claude</c> exited, its pane left <paramref name="state" />.</summary>
        public static ClaudeStop ClaudeExited(TmuxPaneState state)
        {
            return new ClaudeStop(null, exited: true, state);
        }

        /// <summary>No answer: the turn failed (<c>StopFailure</c>) for <paramref name="failure" />.</summary>
        public static ClaudeStop TurnFailed(string failure)
        {
            return new ClaudeStop(null, failure: failure);
        }
    }

    /// <summary>How a claude child's start ended.</summary>
    private enum ClaudeStart
    {
        Started,
        Exited,
        Gone,
        TimedOut,
        Canceled
    }
}
