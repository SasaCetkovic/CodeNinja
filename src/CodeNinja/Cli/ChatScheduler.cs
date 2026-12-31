using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>Mentions must never interrupt a run. Each agent can have at most one run and one pending wakeup.</summary>
/// <remarks>
///     Lock order: this class may check unread mentions under its lock, so nothing may call
///     into the scheduler while it holds the chat's lock. Events are raised outside the lock.
/// </remarks>
internal sealed class ChatScheduler
{
    private readonly Func<string, long, bool> _hasPostedAfter;
    private readonly Func<string, long, bool> _hasUnreadMention;
    private readonly CancellationToken _lifetime;
    private readonly Lock _lock = new();
    private readonly int _maxWakeRuns;
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly List<Task> _wakeTasks = [];
    private bool _closed;
    private int _childWakePauses;
    private bool _dropReported;
    private bool _rootWakes;
    private int _windowQuestions;
    private int _windowRuns;
    private long _window;

    public ChatScheduler(Func<string, long, bool> hasUnreadMention, int maxWakeRuns, CancellationToken lifetime, Func<string, long, bool>? hasPostedAfter = null)
    {
        _hasUnreadMention = hasUnreadMention ?? throw new ArgumentNullException(nameof(hasUnreadMention));
        _hasPostedAfter = hasPostedAfter ?? ((_, _) => false);
        _maxWakeRuns = maxWakeRuns;
        _lifetime = lifetime;
        _slots[SessionChat.MainAgent] = new Slot(SessionChat.MainAgent, null);
    }

    public bool RootWakes
    {
        get
        {
            lock (_lock)
            {
                return _rootWakes;
            }
        }
        set
        {
            lock (_lock)
            {
                _rootWakes = value;
            }
        }
    }

    /// <summary>The wake budget is not checked until <see cref="TryTakeRootWake" />.</summary>
    public bool RootWakeStartable
    {
        get
        {
            lock (_lock)
            {
                var root = _slots[SessionChat.MainAgent];

                return _rootWakes && !_closed && root is { Pending: true, Running: false } && _hasUnreadMention(root.Agent, root.MentionId);
            }
        }
    }

    public bool ChildWakeRunning
    {
        get
        {
            lock (_lock)
            {
                return _wakeTasks.Count > 0;
            }
        }
    }

    /// <summary>The REPL must not draw its prompt while wake work remains.</summary>
    public bool HasWakeWork => ChildWakeRunning || RootWakeStartable;

    public event Action<string, long>? BudgetExhausted;

    // A child joins during its initial Agent run, so a mention must wait for EndRun.
    public void AddChild(string agent, Func<long, long?, CancellationToken, Task> wakeRun)
    {
        ArgumentNullException.ThrowIfNull(wakeRun);
        lock (_lock)
        {
            _slots[agent] = new Slot(agent, wakeRun) { Running = true };
        }
    }

    public void AddChild(string agent, Func<long, CancellationToken, Task> wakeRun)
    {
        ArgumentNullException.ThrowIfNull(wakeRun);
        AddChild(agent, (messageId, _, token) => wakeRun(messageId, token));
    }

    // Called while the initial run still owns the slot. The check runs under the scheduler lock:
    // only inspect immutable launch options and permission snapshots, never a pane or room.
    public void GuardInteractiveWakes(string agent, Func<string?> blocker, Action<long, string> report)
    {
        lock (_lock)
        {
            var slot = _slots[agent];
            slot.WakeBlocker = blocker;
            slot.ReportBlocked = report;
        }
    }

    // Reserve capacity while waiting for a pane, but only spend it when submitting (even if the paste is uncertain).
    public void ConfirmInteractiveWake(string agent)
    {
        lock (_lock)
        {
            _slots[agent].ReservedWindow = null;
        }
    }

    public bool IsRunning(string agent)
    {
        lock (_lock)
        {
            return _slots.TryGetValue(agent, out var slot) && slot.Running;
        }
    }

    public void BeginRun(string agent)
    {
        lock (_lock)
        {
            if (_slots.TryGetValue(agent, out var slot))
            {
                slot.Running = true;
            }
        }
    }

    public void EndRun(string agent)
    {
        var notices = new List<Action>();
        lock (_lock)
        {
            if (_slots.TryGetValue(agent, out var slot))
            {
                slot.Running = false;
                if (slot.Pending)
                {
                    TryStart(slot, notices);
                }
            }
        }

        Raise(notices);
    }

    public void OnMessage(SessionChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        // Operator posts start a new question window even when wakeups are disabled.
        if (message.Sender == SessionChat.OperatorSender)
        {
            lock (_lock)
            {
                _windowQuestions = 0;
            }
        }

        // Side replies carry the fork's addressees for attribution only. Don't wake a child
        // that just finished, or spend another slot on top of the one taken by the fork.
        if (_maxWakeRuns <= 0 || message.AgentReply)
        {
            return;
        }

        var notices = new List<Action>();
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            // Only a post that was stored gets here, so a rejected operator line never resets the budget.
            if (message.Sender == SessionChat.OperatorSender)
            {
                _window++;
                _windowRuns = 0;
                _dropReported = false;
            }

            foreach (var mention in message.Mentions)
            {
                if (mention == message.Sender || !_slots.TryGetValue(mention, out var slot))
                {
                    continue;
                }

                // Operator messages targeting main are answered by main's ephemeral side fork, not a root wake turn.
                if (mention == SessionChat.MainAgent && message.Sender == SessionChat.OperatorSender)
                {
                    continue;
                }

                // Posts raise events outside the chat lock. A late callback for an older, already
                // delivered mention must not replace a newer trigger that is still unread.
                if (!slot.Pending || message.Id > slot.MentionId)
                {
                    slot.Pending = true;
                    slot.MentionId = message.Id;
                    slot.MentionSender = message.Sender;
                }

                if (message.Sender == SessionChat.OperatorSender)
                {
                    slot.OperatorMentionId = Math.Max(slot.OperatorMentionId, message.Id);
                }

                if (!slot.Running)
                {
                    TryStart(slot, notices);
                }
            }
        }

        Raise(notices);
    }

    public void NewWindow()
    {
        lock (_lock)
        {
            _window++;
            _windowRuns = 0;
            _dropReported = false;
            _windowQuestions = 0;
        }
    }

    /// <summary>A handoff is not new user input, so it must not reset either budget.</summary>
    public void ContinueWindow(ChatScheduler previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        int runs;
        bool reported;
        int questions;
        lock (previous._lock)
        {
            runs = previous._windowRuns;
            reported = previous._dropReported;
            questions = previous._windowQuestions;
        }

        lock (_lock)
        {
            _windowRuns = runs;
            _dropReported = reported;
            _windowQuestions = questions;
        }
    }

    /// <summary>
    ///     The REPL serializes this check with <see cref="TryTakeQuestion" />. A concurrent reset can only free slots.
    /// </summary>
    public bool HasQuestionLeft(int max)
    {
        lock (_lock)
        {
            return _windowQuestions < max;
        }
    }

    /// <summary>Even unanswered questions count against the window's budget.</summary>
    public bool TryTakeQuestion(int max)
    {
        lock (_lock)
        {
            if (_windowQuestions >= max)
            {
                return false;
            }

            _windowQuestions++;

            return true;
        }
    }

    /// <summary>On success the caller must call <see cref="EndRun" /> or the root will stay marked as running.</summary>
    public bool TryTakeRootWake(out long messageId, out string sender)
    {
        messageId = 0;
        sender = string.Empty;
        var notices = new List<Action>();
        var taken = false;
        lock (_lock)
        {
            var root = _slots[SessionChat.MainAgent];
            if (_rootWakes && !_closed && root is { Pending: true, Running: false })
            {
                root.Pending = false;
                if (_hasUnreadMention(root.Agent, root.MentionId) && WithinBudget(root, notices))
                {
                    root.Running = true;
                    _windowRuns++;
                    messageId = root.MentionId;
                    sender = root.MentionSender ?? string.Empty;
                    taken = true;
                }
            }
        }

        Raise(notices);

        return taken;
    }

    // A side reply spends one wake slot for the batch. Leave normal delivery and any pending wake intact.
    public bool TryTakeRootFork()
    {
        var notices = new List<Action>();
        lock (_lock)
        {
            var root = _slots[SessionChat.MainAgent];
            if (!_rootWakes || _closed || !root.Running || !root.Pending)
            {
                return false;
            }

            if (WithinBudget(root, notices))
            {
                _windowRuns++;

                return true;
            }
        }

        Raise(notices);

        return false;
    }

    // A check followed by a snapshot would race a new mention from the operator's inbox.
    // Reserve the idle interval under the same lock as TryStart, without holding it across I/O.
    public IDisposable? TryPauseChildWakes()
    {
        lock (_lock)
        {
            if (_wakeTasks.Count != 0) return null;
            _childWakePauses++;
            return new ChildWakePause(this);
        }
    }

    private sealed class ChildWakePause(ChatScheduler scheduler) : IDisposable
    {
        private ChatScheduler? _owner = scheduler;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ResumeChildWakes();
    }

    private void ResumeChildWakes()
    {
        var notices = new List<Action>();
        lock (_lock)
        {
            if (--_childWakePauses != 0 || _closed) return;
            foreach (var slot in _slots.Values)
            {
                if (slot is { WakeRun: not null, Running: false, Pending: true }) TryStart(slot, notices);
            }
        }

        Raise(notices);
    }

    public async Task WaitForChildWakesAsync()
    {
        // A child can start another wake run while we wait.
        while (true)
        {
            Task[] running;
            lock (_lock)
            {
                running = _wakeTasks.ToArray();
            }

            if (running.Length == 0)
            {
                return;
            }

            await Task.WhenAll(running);
        }
    }

    public bool CancelAll()
    {
        lock (_lock)
        {
            var any = false;
            foreach (var slot in _slots.Values)
            {
                if (slot.Pending)
                {
                    slot.Pending = false;
                    slot.OperatorMentionId = 0;
                    any = true;
                }

                if (slot.WakeCancellation is { IsCancellationRequested: false } cancellation)
                {
                    try
                    {
                        cancellation.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    any = true;
                }
            }

            return any;
        }
    }

    public async Task CloseAsync()
    {
        lock (_lock)
        {
            _closed = true;
        }

        CancelAll();
        await WaitForChildWakesAsync();
    }

    private static void Raise(List<Action> notices)
    {
        foreach (var notice in notices)
        {
            try
            {
                notice();
            }
            catch
            {
                // A notice never changes the schedule.
            }
        }
    }

    // Callers hold the lock.
    private void TryStart(Slot slot, List<Action> notices)
    {
        if (_closed)
        {
            slot.Pending = false;
            slot.OperatorMentionId = 0;

            return;
        }

        if (slot.WakeRun is null)
        {
            // The root: the REPL takes it at its prompt; a one-shot run never wakes it.
            slot.Pending &= _rootWakes && _hasUnreadMention(slot.Agent, slot.MentionId);

            return;
        }

        // Leave the mention pending, including an operator's unanswered question, without spending budget.
        if (_childWakePauses != 0) return;

        var operatorMentionId = slot.OperatorMentionId;
        var hasUnread = _hasUnreadMention(slot.Agent, slot.MentionId);
        var needsOperatorReply = operatorMentionId > 0 && !_hasPostedAfter(slot.Agent, operatorMentionId);
        slot.Pending = false;
        slot.OperatorMentionId = 0;
        if (!hasUnread && !needsOperatorReply)
        {
            return;
        }

        var messageId = !hasUnread ? operatorMentionId : slot.MentionId;
        if (slot.WakeBlocker?.Invoke() is { } reason)
        {
            notices.Add(() => slot.ReportBlocked?.Invoke(messageId, reason));
            return;
        }

        if (!WithinBudget(slot, notices))
        {
            return;
        }

        slot.Running = true;
        slot.ReservedWindow = slot.WakeBlocker is null ? null : _window;
        _windowRuns++;
        long? replyForOperator = needsOperatorReply ? operatorMentionId : null;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        slot.WakeCancellation = cancellation;
        var wakeRun = slot.WakeRun;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _wakeTasks.Add(done.Task);

        // Don't inherit the mentioning agent's tool call or log scope.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await wakeRun(messageId, replyForOperator, cancellation.Token);
                }
                catch
                {
                    // A wake run reports its own failure; the schedule goes on.
                }
                finally
                {
                    FinishWake(slot, cancellation, done.Task);
                    done.SetResult();
                }
            });
        }
    }

    // Register the next wake before removing this one so a waiter never sees a gap.
    private void FinishWake(Slot slot, CancellationTokenSource cancellation, Task wake)
    {
        var notices = new List<Action>();
        lock (_lock)
        {
            // An unsubmitted interactive wake never spends another operator input's budget.
            if (slot.ReservedWindow == _window)
            {
                _windowRuns--;
            }

            slot.ReservedWindow = null;
            slot.WakeCancellation = null;
            cancellation.Dispose();
            slot.Running = false;
            if (slot.Pending)
            {
                TryStart(slot, notices);
            }

            _wakeTasks.Remove(wake);
        }

        Raise(notices);
    }

    // Callers hold the lock.
    private bool WithinBudget(Slot slot, List<Action> notices)
    {
        if (_windowRuns < _maxWakeRuns)
        {
            return true;
        }

        if (!_dropReported)
        {
            _dropReported = true;
            var dropped = (slot.Agent, slot.MentionId);
            notices.Add(() => BudgetExhausted?.Invoke(dropped.Agent, dropped.MentionId));
        }

        return false;
    }

    private sealed class Slot(string agent, Func<long, long?, CancellationToken, Task>? wakeRun)
    {
        public string Agent { get; } = agent;

        public Func<long, long?, CancellationToken, Task>? WakeRun { get; } = wakeRun;

        public Func<string?>? WakeBlocker { get; set; }
        public Action<long, string>? ReportBlocked { get; set; }
        public long? ReservedWindow { get; set; }

        public bool Running { get; set; }

        public bool Pending { get; set; }

        public long MentionId { get; set; }

        // A later peer mention must not displace an unanswered operator mention.
        public long OperatorMentionId { get; set; }

        public string? MentionSender { get; set; }

        public CancellationTokenSource? WakeCancellation { get; set; }
    }
}
