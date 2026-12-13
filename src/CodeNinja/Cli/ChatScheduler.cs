using CodeNinja.Session;

namespace CodeNinja.Cli;

/// <summary>
///     When the agents of one session chat run: each member's running or idle state, its single pending wakeup, the wake
///     budget of the current window, and the child wake runs in flight. An agent is running during a root turn (the root)
///     or during its <c>Agent</c> run or a wake run (a child); otherwise it is idle. A mention sets the member's pending
///     wakeup and never interrupts a running member. When an idle member has a pending wakeup it starts a wake run, if it
///     still has unread messages and the window's budget allows one; otherwise the wakeup is dropped, the budget's first
///     drop of a window raising <see cref="BudgetExhausted" />. A child's wake run starts at once, on the thread pool; the
///     root's is only made startable (<see cref="RootWakeStartable" />), for the REPL to take at its input prompt
///     (<see cref="TryTakeRootWake" />), and never in a one-shot run. An agent never has more than one run and one pending
///     wakeup. The window also counts the sub-agent questions put to the user (<see cref="TryTakeQuestion" />), reset where
///     the wake budget is.
/// </summary>
/// <remarks>
///     Lock order: this class may call the chat's <see cref="SessionChat.HasUnread" /> under its lock, so nothing may call
///     into the scheduler while it holds the chat's lock. Events are raised outside the lock.
/// </remarks>
internal sealed class ChatScheduler
{
    private readonly Func<string, long, bool> _hasPostedAfter;
    private readonly Func<string, bool> _hasUnread;
    private readonly CancellationToken _lifetime;
    private readonly Lock _lock = new();
    private readonly int _maxWakeRuns;
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly List<Task> _wakeTasks = [];
    private bool _closed;
    private bool _dropReported;
    private bool _rootWakes;

    // The questions put to the user in the current window (agents.questions.maxPerWindow).
    private int _windowQuestions;
    private int _windowRuns;

    /// <param name="hasUnread">Whether an agent has unread messages (<see cref="SessionChat.HasUnread" />).</param>
    /// <param name="maxWakeRuns"><c>chat.maxWakeRuns</c>: the wake runs one window may start; 0 sets no wakeup at all.</param>
    /// <param name="lifetime">The session's lifetime; every wake run's token is linked to it.</param>
    /// <param name="hasPostedAfter">Whether an agent has posted a message after a given id (<see cref="SessionChat.HasPostedAfter" />).</param>
    public ChatScheduler(Func<string, bool> hasUnread, int maxWakeRuns, CancellationToken lifetime, Func<string, long, bool>? hasPostedAfter = null)
    {
        _hasUnread = hasUnread ?? throw new ArgumentNullException(nameof(hasUnread));
        _hasPostedAfter = hasPostedAfter ?? ((_, _) => false);
        _maxWakeRuns = maxWakeRuns;
        _lifetime = lifetime;
        _slots[SessionChat.MainAgent] = new Slot(SessionChat.MainAgent, null);
    }

    /// <summary>
    ///     Whether mentions may wake the root: true in the interactive REPL, false (the default) in a one-shot run, where a
    ///     wakeup of the root is dropped.
    /// </summary>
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

    /// <summary>
    ///     Whether the root has a wake run to take now: a pending wakeup, idle, with unread messages, in a REPL. The budget
    ///     is checked when it is taken.
    /// </summary>
    public bool RootWakeStartable
    {
        get
        {
            lock (_lock)
            {
                var root = _slots[SessionChat.MainAgent];

                return _rootWakes && !_closed && root is { Pending: true, Running: false } && _hasUnread(root.Agent);
            }
        }
    }

    /// <summary>Whether a child wake run is running now.</summary>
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

    /// <summary>Whether the REPL must not draw its prompt: a child wake run is running, or the root's is startable.</summary>
    public bool HasWakeWork => ChildWakeRunning || RootWakeStartable;

    /// <summary>Raised with the agent and message id of the first wakeup a window's budget drops, outside the lock.</summary>
    public event Action<string, long>? BudgetExhausted;

    /// <summary>
    ///     Adds a sub-agent, running (it joins during its <c>Agent</c> run). <paramref name="wakeRun" /> runs one wake run,
    ///     given the id of the waking mention, the id of an unreplied operator mention (when any), and a token that cancels it.
    /// </summary>
    public void AddChild(string agent, Func<long, long?, CancellationToken, Task> wakeRun)
    {
        ArgumentNullException.ThrowIfNull(wakeRun);
        lock (_lock)
        {
            _slots[agent] = new Slot(agent, wakeRun) { Running = true };
        }
    }

    /// <summary>
    ///     Adds a sub-agent, running (it joins during its <c>Agent</c> run). <paramref name="wakeRun" /> runs one wake run,
    ///     given the id of the latest mention when it started and a token that cancels it.
    /// </summary>
    public void AddChild(string agent, Func<long, CancellationToken, Task> wakeRun)
    {
        ArgumentNullException.ThrowIfNull(wakeRun);
        AddChild(agent, (messageId, _, token) => wakeRun(messageId, token));
    }

    /// <summary>Whether <paramref name="agent" /> is running now.</summary>
    public bool IsRunning(string agent)
    {
        lock (_lock)
        {
            return _slots.TryGetValue(agent, out var slot) && slot.Running;
        }
    }

    /// <summary>Marks <paramref name="agent" /> running: a root turn, or a child's <c>Agent</c> run.</summary>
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

    /// <summary>
    ///     Marks <paramref name="agent" /> idle after a run; a pending wakeup then starts the next wake run, or is dropped when
    ///     nothing is left unread or the budget is used up.
    /// </summary>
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

    /// <summary>
    ///     A stored message: an operator post first starts a new budget window; then each member it mentions, other than its
    ///     sender, gets a pending wakeup (the latest mention's id kept), and an idle one starts a wake run at once. With
    ///     <c>chat.maxWakeRuns</c> at 0 nothing wakes, but an operator post still starts a new question window.
    /// </summary>
    public void OnMessage(SessionChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Sender == SessionChat.OperatorSender)
        {
            lock (_lock)
            {
                _windowQuestions = 0;
            }
        }

        if (_maxWakeRuns <= 0)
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

                slot.Pending = true;
                slot.MentionId = message.Id;
                slot.MentionSender = message.Sender;
                if (message.Sender == SessionChat.OperatorSender)
                {
                    slot.OperatorMentionId = message.Id;
                }

                if (!slot.Running)
                {
                    TryStart(slot, notices);
                }
            }
        }

        Raise(notices);
    }

    /// <summary>Starts a new budget window: a line typed at the prompt (an operator post starts one in <see cref="OnMessage" />).</summary>
    public void NewWindow()
    {
        lock (_lock)
        {
            _windowRuns = 0;
            _dropReported = false;
            _windowQuestions = 0;
        }
    }

    /// <summary>
    ///     Goes on with <paramref name="previous" />'s window, the scheduler of the session this one's replaced: its wake runs
    ///     and questions so far count here, and a drop it reported is not reported again. A one-shot run that hands off stays
    ///     one window.
    /// </summary>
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
    ///     Whether the window can still put a question to the user (<c>agents.questions.maxPerWindow</c>
    ///     <paramref name="max" />), without taking a slot. The REPL checks and takes inside its one-at-a-time fork
    ///     section, and a reset only frees budget, so a take that follows a true here succeeds.
    /// </summary>
    public bool HasQuestionLeft(int max)
    {
        lock (_lock)
        {
            return _windowQuestions < max;
        }
    }

    /// <summary>
    ///     Takes one of the window's <paramref name="max" /> questions for the user (<c>agents.questions.maxPerWindow</c>):
    ///     true and counted while fewer were taken, false once the window has put <paramref name="max" /> to the user (0
    ///     included). A slot taken stays taken, whatever becomes of the question.
    /// </summary>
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

    /// <summary>
    ///     Takes the root's wake run when it is startable: the root becomes running, and the call that took it ends it with
    ///     <see cref="EndRun" />. False when it is not startable, or when the wakeup is dropped instead (nothing unread, or
    ///     the budget used up).
    /// </summary>
    /// <param name="messageId">The latest mention of the root when it was taken.</param>
    /// <param name="sender">That mention's sender.</param>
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
                if (_hasUnread(root.Agent) && WithinBudget(root, notices))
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

    /// <summary>Waits until no child wake run is running, including those started while it waits; it never throws.</summary>
    public async Task WaitForChildWakesAsync()
    {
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

    /// <summary>
    ///     Cancels every running wake run and drops every pending wakeup (the first Ctrl+C). True when it canceled or dropped
    ///     anything.
    /// </summary>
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

    /// <summary>Ends the scheduler with its session: no wakeup starts any more, and the running wake runs are canceled and awaited.</summary>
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

    /// <summary>
    ///     Starts <paramref name="slot" />'s wake run, or drops its wakeup. A root's stays pending, startable, in a REPL.
    ///     Callers hold the lock.
    /// </summary>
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
            slot.Pending &= _rootWakes;

            return;
        }

        var operatorMentionId = slot.OperatorMentionId;
        var hasUnread = _hasUnread(slot.Agent);
        var needsOperatorReply = operatorMentionId > 0 && !_hasPostedAfter(slot.Agent, operatorMentionId);
        slot.Pending = false;
        slot.OperatorMentionId = 0;
        if ((!hasUnread && !needsOperatorReply) || !WithinBudget(slot, notices))
        {
            return;
        }

        slot.Running = true;
        _windowRuns++;
        var messageId = !hasUnread && needsOperatorReply ? operatorMentionId : slot.MentionId;
        long? replyForOperator = needsOperatorReply ? operatorMentionId : null;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        slot.WakeCancellation = cancellation;
        var wakeRun = slot.WakeRun;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _wakeTasks.Add(done.Task);

        // The wake run carries none of the flow that mentioned it (a sibling's tool call, its log scope).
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

    /// <summary>
    ///     A child's wake run ended: it is idle again, and a wakeup set meanwhile starts the next one, listed before this one
    ///     is removed, so a waiter never sees a gap.
    /// </summary>
    private void FinishWake(Slot slot, CancellationTokenSource cancellation, Task wake)
    {
        var notices = new List<Action>();
        lock (_lock)
        {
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

    /// <summary>
    ///     Whether the window's budget allows one more wake run; when not, the wakeup is dropped, and the window's first drop
    ///     is reported. Callers hold the lock.
    /// </summary>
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

    /// <summary>One member's schedule: whether it runs, its pending wakeup and the latest mention, and its wake run.</summary>
    private sealed class Slot(string agent, Func<long, long?, CancellationToken, Task>? wakeRun)
    {
        public string Agent { get; } = agent;

        /// <summary>Runs one wake run of a child; null for the root, whose wake turn the REPL runs.</summary>
        public Func<long, long?, CancellationToken, Task>? WakeRun { get; } = wakeRun;

        public bool Running { get; set; }

        public bool Pending { get; set; }

        public long MentionId { get; set; }

        /// <summary>The latest operator mention waiting for a chat reply; 0 when none.</summary>
        public long OperatorMentionId { get; set; }

        public string? MentionSender { get; set; }

        /// <summary>Cancels the child's wake run in flight; null while none runs.</summary>
        public CancellationTokenSource? WakeCancellation { get; set; }
    }
}
