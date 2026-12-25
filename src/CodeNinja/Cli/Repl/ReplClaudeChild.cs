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
    internal static readonly TimeSpan ClaudeStartTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ClaudePoll = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan ClaudeExitGrace = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan ClaudeRunPoll = TimeSpan.FromSeconds(2);

    // ITimer rejects longer intervals.
    private static readonly TimeSpan _MaxTimerInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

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

        public string JsonLabel { get; }
        public string Started { get; }

        public AgentMode Mode { get; }
        public ChatRoom Room { get; }

        // Hooks must never wait for this gate: a run can hold it while waiting for a hook.
        public SemaphoreSlim Gate { get; } = new(1, 1);

        private string Buffer { get; }
        private TmuxClaudePane? Pane { get; set; }

        private TmuxPanes Tmux => _repl._tmuxPanes!;

        public void Joined(int earlierMessages)
        {
            lock (_lock)
            {
                _earlierMessages = earlierMessages;
            }
        }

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
                        // The user may have typed /exit without closing the pane.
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

        // Sending /exit during a dialog would confirm the highlighted option with Enter.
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
                // The paste ends with Enter, which could accept a pending dialog.
                await WaitWhileDialogAsync(pane, cancellationToken);
                // Claude Code interprets a leading ! as a shell command and / as a slash command.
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
                // Claude may still be waiting for the Stop reply even after cancellation.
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

                pendingReply?.Reply.TrySetResult(null);

                // A Stop can arrive during shutdown. Don't leave its hook waiting for a reply.
                while (run.Stops.Reader.TryRead(out var unread))
                {
                    Commit(new AssistantExchangeUnit(new ChatMessage(ChatRole.Assistant, unread.Message ?? string.Empty)));
                    unread.Reply.TrySetResult(null);
                }
            }
        }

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

        // Waiting on the hook alone can hang if Claude exits or needs the user to answer a dialog.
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

                var idle = TimeSpan.FromMinutes(_repl._settings.Agents?.Claude?.EffectiveIdleMinutes ?? ClaudeRunnerSettings.DefaultIdleMinutes);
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
            if (Interlocked.Exchange(ref _token, null) is { } token)
            {
                _repl.UnregisterClaude(token);
            }
        }
    }

    private sealed class ClaudeRun
    {
        public Channel<ClaudeStop> Stops { get; } = Channel.CreateUnbounded<ClaudeStop>(new UnboundedChannelOptions { SingleReader = true });

        /// <summary>Touched only by the run's own flow.</summary>
        public HashSet<string> Dialogs { get; } = new(StringComparer.Ordinal);
    }

    private sealed class ClaudeStop(string? message, bool exited = false, TmuxPaneState paneState = TmuxPaneState.Alive, string? failure = null)
    {
        public string? Message { get; } = message;

        public bool Exited { get; } = exited;

        public TmuxPaneState PaneState { get; } = paneState;

        public string? Failure { get; } = failure;

        public TaskCompletionSource<string?> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static ClaudeStop Canceled => new(null);

        public static ClaudeStop ClaudeExited(TmuxPaneState state)
        {
            return new ClaudeStop(null, exited: true, state);
        }

        public static ClaudeStop TurnFailed(string failure)
        {
            return new ClaudeStop(null, failure: failure);
        }
    }

    private enum ClaudeStart
    {
        Started,
        Exited,
        Gone,
        TimedOut,
        Canceled
    }
}
