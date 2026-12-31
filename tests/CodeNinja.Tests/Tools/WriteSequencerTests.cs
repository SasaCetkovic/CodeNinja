using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Tools;

/// <summary>
/// AD-6: write/exec calls of one assistant message run one at a time in call order, through the real FICC and the tool
/// invoker. A failed or canceled call does not hold up the rest, one waiting on a call that never runs times out, and
/// calls outside any message never overlap.
/// </summary>
public sealed class WriteSequencerTests : IDisposable
{
    private const string IdSchema = """{"type":"object","properties":{"id":{"type":"string"},"delay":{"type":"integer"}},"required":["id"]}""";

    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-seq-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _events = new();
    private readonly object _lock = new();

    public void Dispose()
    {
        if (Directory.Exists(_sessionFolder)) Directory.Delete(_sessionFolder, recursive: true);
    }

    private ToolInvoker CreateInvoker() => new(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance);

    private void Record(string e)
    {
        lock (_lock) _events.Add(e);
    }

    private ToolFunction Tool(string name, ToolAccess access) =>
        new(name, name + " tool", IdSchema, access, async (args, ct) =>
        {
            string id = ToolArgs.GetString(args, "id")!;
            Record("start:" + id);
            await Task.Delay(ToolArgs.GetInt(args, "delay") ?? 0, ct);
            Record("end:" + id);
            return "ok " + id;
        });

    private static FunctionCallContent Call(string callId, string name, string id, object? delay = null)
    {
        var args = new Dictionary<string, object?> { ["id"] = id };
        if (delay != null) args["delay"] = delay;
        return new FunctionCallContent(callId, name, args);
    }

    /// <summary>
    /// Runs one request whose first response carries <paramref name="calls"/> and whose second is plain text.
    /// </summary>
    private static async Task<List<FunctionResultContent>> RunAsync(IChatClient ficc, IList<AITool> tools, Func<FunctionCallContent[]> calls)
    {
        var results = new List<FunctionResultContent>();
        await foreach (var update in ficc.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")], new ChatOptions { Tools = tools }))
        {
            results.AddRange(update.Contents.OfType<FunctionResultContent>());
        }
        return results;
    }

    private static IChatClient Ficc(ToolInvoker invoker, params Func<FunctionCallContent[]>[] scriptedBatches)
    {
        var fake = new ScriptedChatClient();
        int req = 0;
        fake.OnGetStreamingResponse = (_, _) =>
        {
            int n = Interlocked.Increment(ref req);
            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                await Task.Yield();
                // Odd requests carry the batch for the next request; even requests finish the turn.
                int batch = (n - 1) / 2;
                if (n % 2 == 1 && batch < scriptedBatches.Length)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [.. scriptedBatches[batch]()]);
                }
                else
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
                }
            }
            return Stream();
        };
        return FunctionInvocation.Wrap(fake, new ToolSettings(), invoker);
    }

    private int IndexOf(string e)
    {
        lock (_lock)
        {
            int i = _events.IndexOf(e);
            Assert.True(i >= 0, $"event {e} missing from [{string.Join(", ", _events)}]");
            return i;
        }
    }

    [Fact]
    public async Task OneMessage_WritesRunInOrderWithoutOverlap_ReadRunsConcurrently()
    {
        var tools = new List<AITool> { Tool("Write", ToolAccess.Write), Tool("Edit", ToolAccess.Write), Tool("Read", ToolAccess.Read) };
        FunctionCallContent[] Batch() =>
        [
            Call("c0", "Write", "A", 300),
            Call("c1", "Read", "R"),
            Call("c2", "Edit", "B", 50),
            Call("c3", "Write", "C")
        ];

        var results = await RunAsync(Ficc(CreateInvoker(), Batch), tools, Batch);

        Assert.Equal(["ok A", "ok R", "ok B", "ok C"], results.Select(r => r.Result as string));
        Assert.True(IndexOf("start:R") < IndexOf("end:A"), "Read must not wait for the write");
        Assert.True(IndexOf("end:A") < IndexOf("start:B"), "B started before A finished");
        Assert.True(IndexOf("end:B") < IndexOf("start:C"), "C started before B finished");
    }

    [Fact]
    public async Task FirstWriteThrows_RestStillRun()
    {
        var failing = new ToolFunction("Boom", "d", IdSchema, ToolAccess.Exec, (_, _) => throw new InvalidOperationException("kaboom"));
        var tools = new List<AITool> { failing, Tool("Write", ToolAccess.Write), Tool("Edit", ToolAccess.Write) };
        FunctionCallContent[] Batch() =>
        [
            Call("c0", "Boom", "X"),
            new FunctionCallContent("c1", "Write", new Dictionary<string, object?> { ["id"] = 42 }),
            Call("c2", "Edit", "B", 100),
            Call("c3", "Write", "C")
        ];

        var results = await RunAsync(Ficc(CreateInvoker(), Batch), tools, Batch);

        // Neither the throwing call nor the one that fails validation holds up the calls after it.
        Assert.Equal("error: kaboom", results[0].Result as string);
        Assert.StartsWith("error: invalid arguments for Write", results[1].Result as string);
        Assert.Equal(["ok B", "ok C"], results.Skip(2).Select(r => r.Result as string));
        Assert.True(IndexOf("end:B") < IndexOf("start:C"));
    }

    [Fact]
    public async Task CanceledWait_ReturnsCanceledError_AndReleasesLaterCalls()
    {
        var write = Tool("Write", ToolAccess.Write);
        var invoker = CreateInvoker();
        var c0 = Call("c0", "Write", "A");
        var c1 = Call("c1", "Write", "B");
        var c2 = Call("c2", "Write", "C");
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "go"),
            new(ChatRole.Assistant, [c0, c1, c2])
        };
        var options = new ChatOptions { Tools = [write] };

        FunctionInvocationContext Context(FunctionCallContent call, int index) => new()
        {
            Function = write,
            Arguments = new AIFunctionArguments(call.Arguments),
            CallContent = call,
            Messages = messages,
            Options = options,
            Iteration = 0,
            FunctionCallIndex = index,
            FunctionCount = 3
        };

        // c0 has not run yet, so c1 waits; cancelling the wait returns an error instead of hanging or throwing.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var b = await invoker.InvokeAsync(Context(c1, 1), cts.Token);
        Assert.Equal("error: canceled", b);
        Assert.DoesNotContain("start:B", _events);

        // c2 still waits for c0 (and the canceled c1 counts as finished).
        var cTask = invoker.InvokeAsync(Context(c2, 2), CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.False(cTask.IsCompleted);

        Assert.Equal("ok A", await invoker.InvokeAsync(Context(c0, 0), CancellationToken.None));
        Assert.Equal("ok C", await cTask.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task BudgetedSlot_UsesItsOwnAllowanceAfterEarlierWaits_EvenWhenOwnerArrivesLater()
    {
        var clock = new SequencerClock();
        var sequencer = new WriteSequencer(TimeSpan.FromSeconds(120), clock);
        var edit = Tool("Edit", ToolAccess.Write);
        var verify = BudgetedTool();
        var contexts = BatchContexts(edit, verify, edit);

        using var first = await sequencer.EnterAsync(contexts[0], CancellationToken.None);
        var last = sequencer.EnterAsync(contexts[2], CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(119));
        Assert.False(last.IsCompleted);
        first.Dispose();
        // Wait until the follower has passed the earlier slot and armed Verify's timer.
        await clock.BudgetTimerArmed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var verification = await sequencer.EnterAsync(contexts[1], CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(121));
        Assert.False(last.IsCompleted);
        verification.Dispose();
        using var follower = await last.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task BudgetedSlot_UsesSharedRemainingTime_AndDoesNotExtendOrdinaryPredecessor()
    {
        var clock = new SequencerClock();
        var sequencer = new WriteSequencer(TimeSpan.FromSeconds(120), clock);
        var verify = BudgetedTool();
        var edit = Tool("Edit", ToolAccess.Write);
        var contexts = BatchContexts(verify, edit, edit);

        using var verification = await sequencer.EnterAsync(contexts[0], CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(121));
        // Arriving late grants only 29s, not another 150s.
        var middle = sequencer.EnterAsync(contexts[1], CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(29));
        await Assert.ThrowsAsync<WriteSequencer.BudgetTimeoutException>(async () =>
        {
            using var unexpected = await middle.WaitAsync(TimeSpan.FromSeconds(10));
        });
        verification.Dispose();

        // Ordinary dependencies still have the ordinary timeout, even in a batch with Verify.
        var secondBatch = BatchContexts(verify, edit, edit);
        using (await sequencer.EnterAsync(secondBatch[0], CancellationToken.None)) { }
        var last = sequencer.EnterAsync(secondBatch[2], CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(120));
        var ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            using var unexpected = await last.WaitAsync(TimeSpan.FromSeconds(10));
        });
        Assert.Contains("preceding call 'Edit'", ex.Message);
    }

    private static ToolFunction BudgetedTool() => new("Verify", "verify", IdSchema, ToolAccess.Exec, (_, _) => Task.FromResult("ok"))
    {
        SequencingBudget = TimeSpan.FromSeconds(150)
    };

    private static FunctionInvocationContext[] BatchContexts(params ToolFunction[] functions)
    {
        var calls = functions.Select((function, i) => Call($"c{i}", function.Name, "test")).ToArray();
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [.. calls]) };
        var options = new ChatOptions { Tools = [.. functions.Distinct()] };
        return calls.Select((call, i) => new FunctionInvocationContext
        {
            Function = functions[i],
            Arguments = new AIFunctionArguments(call.Arguments),
            CallContent = call,
            Messages = messages,
            Options = options,
            FunctionCallIndex = i,
            FunctionCount = calls.Length
        }).ToArray();
    }

    private sealed class SequencerClock : TimeProvider
    {
        private readonly ManualTimeProvider _clock = new();

        public TaskCompletionSource BudgetTimerArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _clock.GetUtcNow().Ticks;
        public void Advance(TimeSpan by) => _clock.Advance(by);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _clock.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(150)) BudgetTimerArmed.TrySetResult();
            return timer;
        }
    }

    [Fact]
    public async Task CallsNotInMessages_UseFallbackLock_AndNeverInterleave()
    {
        var write = Tool("Write", ToolAccess.Write);
        var invoker = CreateInvoker();

        FunctionInvocationContext Context(string callId, string id) => new()
        {
            Function = write,
            Arguments = new AIFunctionArguments(new Dictionary<string, object?> { ["id"] = id, ["delay"] = 150 }),
            CallContent = new FunctionCallContent(callId, "Write", new Dictionary<string, object?> { ["id"] = id, ["delay"] = 150 })
            // No Messages: the batch lookup fails and the session-wide fallback lock is used.
        };

        var first = invoker.InvokeAsync(Context("x0", "A"), CancellationToken.None).AsTask();
        var second = invoker.InvokeAsync(Context("x1", "B"), CancellationToken.None).AsTask();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("ok A", await first);
        Assert.Equal("ok B", await second);
        List<string> events;
        lock (_lock) events = _events.ToList();
        Assert.Equal(4, events.Count);
        // Whichever ran first finished before the other started.
        Assert.Equal(events[0].Replace("start:", "end:"), events[1]);
        Assert.StartsWith("start:", events[2]);
        Assert.Equal(events[2].Replace("start:", "end:"), events[3]);
    }

    [Fact]
    public async Task ToolInvoker_DroppedPrecedingCall_ReturnsTimedOutError()
    {
        var write = Tool("Write", ToolAccess.Write);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(TimeoutSeconds: 1), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance);
        var c0 = Call("c0", "Write", "A");
        var c1 = Call("c1", "Write", "B");
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [c0, c1]) };
        var options = new ChatOptions { Tools = [write] };

        var context1 = new FunctionInvocationContext
        {
            Function = write,
            Arguments = new AIFunctionArguments(c1.Arguments),
            CallContent = c1,
            Messages = messages,
            Options = options,
            FunctionCallIndex = 1,
            FunctionCount = 2
        };

        // c0 was never invoked; c1 times out through ToolInvoker.
        var result = await invoker.InvokeAsync(context1, CancellationToken.None);
        Assert.Equal("error: timed out after 1s", result);
        Assert.DoesNotContain("start:B", _events);
    }
}
