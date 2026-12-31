using System.Collections.Concurrent;
using CodeNinja.Cli;
using CodeNinja.Session;

namespace CodeNinja.Tests.Cli;

/// <summary>
/// The session chat's scheduler on its own, with the unread state scripted: idle versus running mentions, coalescing to
/// one wake run, dropping a wakeup with nothing unread, no overlapping runs, the budget window and its one report,
/// cancel-all, self-mentions and the root's wakeup in the REPL and in a one-shot run.
/// </summary>
public sealed class ChatSchedulerTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, long> _lastPosted = new();
    private readonly ConcurrentDictionary<string, bool> _unread = new();
    private long _ids;

    private ChatScheduler New(int maxWakeRuns = 10, CancellationToken lifetime = default) =>
        new((agent, _) => _unread.GetValueOrDefault(agent), maxWakeRuns, lifetime, (agent, afterId) => _lastPosted.GetValueOrDefault(agent) > afterId);

    private SessionChatMessage Message(string sender, params string[] mentions)
    {
        foreach (var mention in mentions)
            _unread[mention] = true;
        return new SessionChatMessage("s", Interlocked.Increment(ref _ids), sender, DateTime.UtcNow, "text", mentions);
    }

    /// <summary>A child whose wake runs are recorded and each held until <see cref="Release"/>.</summary>
    private sealed class Child(ConcurrentDictionary<string, bool> unread, string id)
    {
        private readonly SemaphoreSlim _release = new(0);
        private int _running;
        public ConcurrentQueue<long> Runs { get; } = new();
        public SemaphoreSlim Started { get; } = new(0);
        public int MaxConcurrent;
        public CancellationToken LastToken;

        public async Task RunAsync(long messageId, CancellationToken token)
        {
            int now = Interlocked.Increment(ref _running);
            InterlockedMax(ref MaxConcurrent, now);
            LastToken = token;
            Runs.Enqueue(messageId);
            // A wake run reads what woke it.
            unread[id] = false;
            Started.Release();
            try
            {
                await _release.WaitAsync(token);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        public void Release() => _release.Release();

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
            {
            }
        }
    }

    private Child AddIdleChild(ChatScheduler scheduler, string id = "agent-1")
    {
        var child = new Child(_unread, id);
        scheduler.AddChild(id, child.RunAsync);
        scheduler.EndRun(id);
        return child;
    }

    [Fact]
    public void RootForks_OnlyRunDuringInteractiveTurns_AndShareTheWakeBudget()
    {
        var scheduler = New(maxWakeRuns: 1);
        scheduler.BeginRun("main");
        Assert.False(scheduler.TryTakeRootFork());
        scheduler.RootWakes = true;
        scheduler.OnMessage(Message("agent-1", "main"));
        Assert.True(scheduler.TryTakeRootFork());
        Assert.False(scheduler.TryTakeRootFork());
        scheduler.EndRun("main");
        Assert.False(scheduler.TryTakeRootWake(out _, out _));
        scheduler.NewWindow();
        Assert.False(scheduler.TryTakeRootFork());
        scheduler.BeginRun("main");
        scheduler.OnMessage(Message("agent-2", "main"));
        Assert.True(scheduler.TryTakeRootFork());
    }

    [Fact]
    public async Task AnIdleChild_MentionedOnce_StartsOneWakeRunAtOnce_WithTheMessageId()
    {
        var scheduler = New();
        var child = AddIdleChild(scheduler);

        var message = Message("main", "agent-1");
        scheduler.OnMessage(message);

        Assert.True(await child.Started.WaitAsync(Wait));
        Assert.True(scheduler.IsRunning("agent-1"));
        Assert.True(scheduler.ChildWakeRunning);
        Assert.True(scheduler.HasWakeWork);
        child.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);
        Assert.Equal([message.Id], child.Runs);
        Assert.False(scheduler.IsRunning("agent-1"));
        Assert.False(scheduler.HasWakeWork);
    }

    [Fact]
    public async Task ARunningChild_IsNotInterrupted_AndWakesOnceAfterItsRun_WhenSomethingIsStillUnread()
    {
        var scheduler = New();
        var child = new Child(_unread, "agent-1");
        scheduler.AddChild("agent-1", child.RunAsync);

        // Three mentions during its Agent run coalesce into one wakeup.
        scheduler.OnMessage(Message("main", "agent-1"));
        var delayed = Message("agent-2", "agent-1");
        var last = Message("main", "agent-1");
        scheduler.OnMessage(last);
        scheduler.OnMessage(delayed);
        Assert.Empty(child.Runs);

        scheduler.EndRun("agent-1");
        Assert.True(await child.Started.WaitAsync(Wait));
        child.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);

        Assert.Equal([last.Id], child.Runs);
    }

    [Fact]
    public void ARunningChild_WhoReadEverything_GetsNoWakeRun()
    {
        var scheduler = New();
        var child = new Child(_unread, "agent-1");
        scheduler.AddChild("agent-1", child.RunAsync);
        scheduler.OnMessage(Message("agent-2", "agent-1"));

        // Its next tool result delivered the message.
        _unread["agent-1"] = false;
        scheduler.EndRun("agent-1");

        Assert.Empty(child.Runs);
        Assert.False(scheduler.ChildWakeRunning);
    }

    [Fact]
    public async Task MentionsDuringAWakeRun_StartTheNextOneOnlyAfterIt_NeverTwoAtOnce()
    {
        var scheduler = New();
        var child = AddIdleChild(scheduler);
        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.True(await child.Started.WaitAsync(Wait));

        scheduler.OnMessage(Message("main", "agent-1"));
        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.Single(child.Runs);

        child.Release();
        Assert.True(await child.Started.WaitAsync(Wait));
        child.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);

        Assert.Equal(2, child.Runs.Count);
        Assert.Equal(1, child.MaxConcurrent);
    }

    [Fact]
    public async Task ChildWakePauseRequiresIdleAndPreservesMentionsUntilReleasedOrClosed()
    {
        var scheduler = New(maxWakeRuns: 2);
        var child = AddIdleChild(scheduler);
        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.True(await child.Started.WaitAsync(Wait));
        Assert.Null(scheduler.TryPauseChildWakes());
        child.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);

        using (var pause = scheduler.TryPauseChildWakes())
        {
            Assert.NotNull(pause);
            scheduler.OnMessage(Message("main", "agent-1"));
            scheduler.OnMessage(Message("main", "agent-1"));
            Assert.False(scheduler.ChildWakeRunning);
        }
        Assert.True(await child.Started.WaitAsync(Wait));
        Assert.Equal([1L, 3L], child.Runs);
        child.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);

        using (scheduler.TryPauseChildWakes())
        {
            scheduler.OnMessage(Message("operator", "agent-1"));
            await scheduler.CloseAsync().WaitAsync(Wait);
        }
        Assert.Equal([1L, 3L], child.Runs);
    }

    [Fact]
    public void AMessageWithoutMentions_WakesNoOne()
    {
        var scheduler = New();
        var child = AddIdleChild(scheduler);
        scheduler.RootWakes = true;
        _unread["agent-1"] = true;
        _unread["main"] = true;

        scheduler.OnMessage(Message("operator"));
        scheduler.OnMessage(Message("main"));

        Assert.Empty(child.Runs);
        Assert.False(scheduler.HasWakeWork);
        Assert.False(scheduler.RootWakeStartable);
    }

    [Fact]
    public void ASelfMention_WakesNothing()
    {
        var scheduler = New();
        var child = AddIdleChild(scheduler);

        scheduler.OnMessage(Message("agent-1", "agent-1"));

        Assert.Empty(child.Runs);
        Assert.False(scheduler.HasWakeWork);
    }

    [Fact]
    public async Task InteractiveGuard_RefusesOnceWithoutSpendingBudgetOrRetryingUntilAnotherMention()
    {
        var scheduler = New(maxWakeRuns: 1);
        var child = AddIdleChild(scheduler);
        var reports = new List<(long, string)>();
        string? reason = "grants changed";
        scheduler.GuardInteractiveWakes("agent-1", () => reason, (id, why) => reports.Add((id, why)));
        var blocked = Message("main", "agent-1");
        scheduler.OnMessage(blocked);
        Assert.Equal([(blocked.Id, "grants changed")], reports);
        Assert.True(_unread["agent-1"]);
        Assert.False(scheduler.HasWakeWork);

        reason = null;
        scheduler.OnMessage(Message("main"));
        Assert.Empty(child.Runs);
        var retry = Message("main", "agent-1");
        scheduler.OnMessage(retry);
        Assert.True(await child.Started.WaitAsync(Wait));
        scheduler.ConfirmInteractiveWake("agent-1");
        child.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);
        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.Equal([retry.Id], child.Runs);
        Assert.False(scheduler.HasWakeWork);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsubmittedInteractiveWake_RefundsOnlyItsOwnWindow(bool newWindow)
    {
        var scheduler = New(maxWakeRuns: 1);
        var child = AddIdleChild(scheduler);
        scheduler.GuardInteractiveWakes("agent-1", () => null, (_, _) => { });
        var other = AddIdleChild(scheduler, "agent-2");
        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.True(await child.Started.WaitAsync(Wait));
        if (newWindow)
        {
            scheduler.OnMessage(Message("operator", "agent-2"));
            Assert.True(await other.Started.WaitAsync(Wait));
            other.Release();
        }

        child.Release(); // pane failed to reopen; no confirmation
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);
        scheduler.OnMessage(Message("main", "agent-2"));
        if (!newWindow)
        {
            Assert.True(await other.Started.WaitAsync(Wait));
            other.Release();
        }

        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);
        Assert.Single(other.Runs);
    }

    [Fact]
    public async Task TheBudget_DropsWakeupsOverItReportingTheFirstDropOnce_UntilANewWindow()
    {
        var scheduler = New(maxWakeRuns: 1);
        var reports = new List<(string, long)>();
        scheduler.BudgetExhausted += (agent, id) => reports.Add((agent, id));
        var first = AddIdleChild(scheduler, "agent-1");
        var second = AddIdleChild(scheduler, "agent-2");

        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.True(await first.Started.WaitAsync(Wait));
        var dropped = Message("agent-1", "agent-2");
        scheduler.OnMessage(dropped);
        scheduler.OnMessage(Message("agent-1", "agent-2"));
        first.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);

        Assert.Empty(second.Runs);
        Assert.Equal([("agent-2", dropped.Id)], reports);

        scheduler.NewWindow();
        scheduler.OnMessage(Message("main", "agent-2"));
        Assert.True(await second.Started.WaitAsync(Wait));
        second.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);
        Assert.Single(second.Runs);
    }

    [Fact]
    public async Task AStoredOperatorPost_StartsANewWindow_BeforeItsMentionsAreScheduled()
    {
        var scheduler = New(maxWakeRuns: 1);
        var child = AddIdleChild(scheduler);
        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.True(await child.Started.WaitAsync(Wait));
        child.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);

        // The window is used up for an agent's mention, but an operator post starts a new one.
        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.Single(child.Runs);
        var operatorPost = Message("operator", "agent-1");
        scheduler.OnMessage(operatorPost);
        Assert.True(await child.Started.WaitAsync(Wait));
        child.Release();
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);

        Assert.Equal(operatorPost.Id, child.Runs.Last());
    }

    [Fact]
    public void ZeroWakeRuns_MeansMentionsNeverWake_AndNothingIsReported()
    {
        var scheduler = New(maxWakeRuns: 0);
        var reports = 0;
        scheduler.BudgetExhausted += (_, _) => reports++;
        var child = AddIdleChild(scheduler);
        scheduler.RootWakes = true;

        scheduler.OnMessage(Message("operator", "agent-1", "main"));

        Assert.Empty(child.Runs);
        Assert.False(scheduler.RootWakeStartable);
        Assert.Equal(0, reports);
    }

    [Fact]
    public async Task CancelAll_CancelsTheRunningWakeRuns_DropsThePendingWakeups_AndSaysWhetherThereWasAny()
    {
        var scheduler = New();
        var child = AddIdleChild(scheduler);
        Assert.False(scheduler.CancelAll());

        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.True(await child.Started.WaitAsync(Wait));
        scheduler.OnMessage(Message("main", "agent-1"));

        Assert.True(scheduler.CancelAll());
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);

        Assert.True(child.LastToken.IsCancellationRequested);
        Assert.Single(child.Runs);
        Assert.False(scheduler.CancelAll());
    }

    [Fact]
    public async Task CloseAsync_CancelsAndAwaitsTheWakeRuns_AndNoWakeupStartsAfterIt()
    {
        var scheduler = New();
        var child = AddIdleChild(scheduler);
        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.True(await child.Started.WaitAsync(Wait));

        await scheduler.CloseAsync().WaitAsync(Wait);
        Assert.False(scheduler.ChildWakeRunning);

        scheduler.OnMessage(Message("main", "agent-1"));
        Assert.Single(child.Runs);
    }

    [Fact]
    public void TheRoot_IsStartableOnlyInTheRepl_AndTakingItMakesItRunning()
    {
        var scheduler = New();
        var message = Message("agent-1", "main");
        scheduler.OnMessage(message);

        // A one-shot run never wakes the root: the wakeup is dropped.
        Assert.False(scheduler.RootWakeStartable);
        Assert.False(scheduler.TryTakeRootWake(out _, out _));

        scheduler.RootWakes = true;
        scheduler.OnMessage(message);
        Assert.True(scheduler.RootWakeStartable);
        Assert.True(scheduler.HasWakeWork);
        Assert.True(scheduler.TryTakeRootWake(out var id, out var sender));
        Assert.Equal((message.Id, "agent-1"), (id, sender));
        Assert.True(scheduler.IsRunning("main"));
        Assert.False(scheduler.RootWakeStartable);

        // A mention while it runs waits for its run to end.
        scheduler.OnMessage(Message("agent-1", "main"));
        Assert.False(scheduler.RootWakeStartable);
        scheduler.EndRun("main");
        Assert.True(scheduler.RootWakeStartable);

        // Nothing left unread: the wakeup is dropped when taken.
        _unread["main"] = false;
        Assert.False(scheduler.TryTakeRootWake(out _, out _));
        Assert.False(scheduler.RootWakeStartable);
    }

    [Fact]
    public void AnOperatorMentionOfMain_DoesNotScheduleARootWake_ButStillResetsTheWindow()
    {
        var scheduler = New(maxWakeRuns: 1);
        scheduler.RootWakes = true;
        Assert.True(scheduler.TryTakeQuestion(1));
        Assert.False(scheduler.TryTakeQuestion(1));

        scheduler.OnMessage(Message(SessionChat.OperatorSender, "main"));

        Assert.False(scheduler.RootWakeStartable);
        Assert.False(scheduler.TryTakeRootWake(out _, out _));
        Assert.True(scheduler.TryTakeQuestion(1));
    }

    [Fact]
    public async Task ARunningChild_MentionedByOperator_WhoReadWithoutPosting_StillWakesAfterItsRun()
    {
        var scheduler = New();
        var woke = new ConcurrentQueue<(long MessageId, long? OperatorId)>();
        var started = new SemaphoreSlim(0);
        scheduler.AddChild("agent-1", (messageId, operatorId, _) =>
        {
            woke.Enqueue((messageId, operatorId));
            started.Release();
            return Task.CompletedTask;
        });

        var op = Message(SessionChat.OperatorSender, "agent-1");
        scheduler.OnMessage(op);
        // The child read the message mid-run, but never posted a reply.
        _unread["agent-1"] = false;
        scheduler.EndRun("agent-1");

        Assert.True(await started.WaitAsync(Wait));
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);
        Assert.Equal([(op.Id, (long?)op.Id)], woke);

        // Once the child DOES post after the operator mention, reading mid-run drops the wake as expected.
        scheduler.BeginRun("agent-1");
        var op2 = Message(SessionChat.OperatorSender, "agent-1");
        scheduler.OnMessage(op2);
        _unread["agent-1"] = false;
        _lastPosted["agent-1"] = op2.Id + 1;
        scheduler.EndRun("agent-1");
        await scheduler.WaitForChildWakesAsync().WaitAsync(Wait);
        Assert.Single(woke);
    }

    [Fact]
    public async Task ContinueWindow_CarriesTheRunsAndTheReportOver()
    {
        var previous = New(maxWakeRuns: 1);
        var child = AddIdleChild(previous);
        previous.OnMessage(Message("main", "agent-1"));
        Assert.True(await child.Started.WaitAsync(Wait));
        child.Release();
        await previous.WaitForChildWakesAsync().WaitAsync(Wait);

        var next = New(maxWakeRuns: 1);
        next.ContinueWindow(previous);
        var reports = 0;
        next.BudgetExhausted += (_, _) => reports++;
        var other = AddIdleChild(next, "agent-2");
        next.OnMessage(Message("main", "agent-2"));

        Assert.Empty(other.Runs);
        Assert.Equal(1, reports);
    }

    [Fact]
    public void Questions_AreCountedPerWindow_UpToTheMax_AndANewWindowResetsTheCount()
    {
        var scheduler = New();

        Assert.True(scheduler.TryTakeQuestion(2));
        Assert.True(scheduler.TryTakeQuestion(2));
        Assert.False(scheduler.TryTakeQuestion(2));
        Assert.False(scheduler.TryTakeQuestion(2));

        // A line submitted at the prompt starts a new window.
        scheduler.NewWindow();
        Assert.True(scheduler.TryTakeQuestion(2));
    }

    [Fact]
    public void ZeroQuestionsPerWindow_TakesNone()
    {
        var scheduler = New();

        Assert.False(scheduler.TryTakeQuestion(0));
        scheduler.NewWindow();
        Assert.False(scheduler.TryTakeQuestion(0));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(0)]
    public void AStoredOperatorPost_StartsANewQuestionWindow_EvenWithNoWakeRuns_AndAnAgentsPostDoesNot(int maxWakeRuns)
    {
        var scheduler = New(maxWakeRuns);
        Assert.True(scheduler.TryTakeQuestion(1));
        Assert.False(scheduler.TryTakeQuestion(1));

        scheduler.OnMessage(Message("agent-1"));
        Assert.False(scheduler.TryTakeQuestion(1));

        scheduler.OnMessage(Message(SessionChat.OperatorSender));
        Assert.True(scheduler.TryTakeQuestion(1));
    }

    [Fact]
    public void ContinueWindow_CarriesTheQuestionsOver()
    {
        var previous = New();
        Assert.True(previous.TryTakeQuestion(2));
        var next = New();

        next.ContinueWindow(previous);

        Assert.True(next.TryTakeQuestion(2));
        Assert.False(next.TryTakeQuestion(2));
    }
}
