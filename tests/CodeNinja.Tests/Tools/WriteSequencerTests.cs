using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

/// <summary>
/// AD-6: write/exec calls of one assistant message run one at a time in call order, through the real FICC.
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

    private ToolInvoker CreateInvoker() => new(_sessionFolder, "sess-1", new ToolSettings());

    private void Record(string e)
    {
        lock (_lock) _events.Add(e);
    }

    private ToolFunction Tool(string name, string access) =>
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
        var tools = new List<AITool> { Tool("Write", "write"), Tool("Edit", "write"), Tool("Read", "read") };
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
    public async Task FirstWriteFailsValidation_RestStillRunInOrder()
    {
        var tools = new List<AITool> { Tool("Write", "write"), Tool("Edit", "write") };
        FunctionCallContent[] Batch() =>
        [
            new FunctionCallContent("c0", "Write", new Dictionary<string, object?> { ["id"] = 42 }),
            Call("c1", "Edit", "B", 100),
            Call("c2", "Write", "C")
        ];

        var results = await RunAsync(Ficc(CreateInvoker(), Batch), tools, Batch);

        Assert.StartsWith("error: invalid arguments for Write", results[0].Result as string);
        Assert.Equal(["ok B", "ok C"], results.Skip(1).Select(r => r.Result as string));
        Assert.True(IndexOf("end:B") < IndexOf("start:C"));
    }

    [Fact]
    public async Task FirstWriteThrows_RestStillRun()
    {
        var failing = new ToolFunction("Boom", "d", IdSchema, "exec", (_, _) => throw new InvalidOperationException("kaboom"));
        var tools = new List<AITool> { failing, Tool("Write", "write") };
        FunctionCallContent[] Batch() => [Call("c0", "Boom", "X"), Call("c1", "Write", "C")];

        var results = await RunAsync(Ficc(CreateInvoker(), Batch), tools, Batch);

        Assert.Equal("error: kaboom", results[0].Result as string);
        Assert.Equal("ok C", results[1].Result as string);
    }

    [Fact]
    public async Task SecondRequest_ReusingIterationZeroAndCallIds_DoesNotDeadlock()
    {
        var tools = new List<AITool> { Tool("Write", "write") };
        var invoker = CreateInvoker();
        FunctionCallContent[] First() => [Call("c0", "Write", "A1"), Call("c1", "Write", "B1")];
        FunctionCallContent[] Second() => [Call("c0", "Write", "A2"), Call("c1", "Write", "B2")];

        var r1 = await RunAsync(Ficc(invoker, First), tools, First);
        var run2 = RunAsync(Ficc(invoker, Second), tools, Second);
        var finished = await Task.WhenAny(run2, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(run2, finished);
        Assert.Equal(["ok A1", "ok B1"], r1.Select(r => r.Result as string));
        Assert.Equal(["ok A2", "ok B2"], (await run2).Select(r => r.Result as string));
    }

    [Fact]
    public async Task UnresolvedEarlierCall_IsSkipped_NotWaitedOn()
    {
        // A call FICC resolves only through AdditionalTools (like InvalidToolCall) never fills a slot in ChatOptions.Tools.
        var extra = new ToolFunction("Extra", "d", IdSchema, "exec", (_, _) => Task.FromResult("extra"));
        var tools = new List<AITool> { Tool("Write", "write") };
        var invoker = CreateInvoker();
        FunctionCallContent[] Batch() => [Call("c0", "Extra", "X"), Call("c1", "Write", "C")];

        var fake = new ScriptedChatClient();
        int req = 0;
        fake.OnGetStreamingResponse = (_, _) =>
        {
            int n = Interlocked.Increment(ref req);
            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                await Task.Yield();
                yield return n == 1 ? new ChatResponseUpdate(ChatRole.Assistant, [.. Batch()]) : new ChatResponseUpdate(ChatRole.Assistant, "done");
            }
            return Stream();
        };
        var ficc = FunctionInvocation.Wrap(fake, new ToolSettings(), invoker, [extra]);

        var run = RunAsync(ficc, tools, Batch);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal(["extra", "ok C"], (await run).Select(r => r.Result as string));
    }

    [Fact]
    public async Task CancelledWait_ReturnsCancelledError_AndReleasesLaterCalls()
    {
        var write = Tool("Write", "write");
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
        Assert.Equal("error: cancelled", b);
        Assert.DoesNotContain("start:B", _events);

        // c2 still waits for c0 (and the cancelled c1 counts as finished).
        var cTask = invoker.InvokeAsync(Context(c2, 2), CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.False(cTask.IsCompleted);

        Assert.Equal("ok A", await invoker.InvokeAsync(Context(c0, 0), CancellationToken.None));
        Assert.Equal("ok C", await cTask.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task IndexMismatch_FallsBackToCallIdPosition()
    {
        var write = Tool("Write", "write");
        var invoker = CreateInvoker();
        var c0 = Call("c0", "Write", "A");
        var c1 = Call("c1", "Write", "B");
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [c0, c1]) };
        var options = new ChatOptions { Tools = [write] };

        // A wrong FunctionCallIndex (0) for c1: the CallId's position (1) is used, so c1 still waits for c0.
        var bTask = invoker.InvokeAsync(new FunctionInvocationContext
        {
            Function = write, Arguments = new AIFunctionArguments(c1.Arguments), CallContent = c1,
            Messages = messages, Options = options, FunctionCallIndex = 0, FunctionCount = 2
        }, CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.False(bTask.IsCompleted);

        await invoker.InvokeAsync(new FunctionInvocationContext
        {
            Function = write, Arguments = new AIFunctionArguments(c0.Arguments), CallContent = c0,
            Messages = messages, Options = options, FunctionCallIndex = 0, FunctionCount = 2
        }, CancellationToken.None);
        Assert.Equal("ok B", await bTask.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task RealFicc_ContextMessages_HoldCurrentCallAtFunctionCallIndex()
    {
        // Contract the sequencer relies on: the trailing assistant message(s) in context.Messages list this iteration's
        // non-informational calls, with context.CallContent at position FunctionCallIndex (not the fallback path).
        var tools = new List<AITool> { Tool("Write", "write"), Tool("Read", "read") };
        var observed = new List<(int Index, int Found, bool SameObject)>();

        var fake = new ScriptedChatClient();
        int req = 0;
        fake.OnGetStreamingResponse = (_, _) =>
        {
            int n = Interlocked.Increment(ref req);
            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                await Task.Yield();
                if (n == 1)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, "thinking about it");
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [Call("c0", "Write", "A"), Call("c1", "Read", "R")]);
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [Call("c2", "Write", "B")]);
                }
                else
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
                }
            }
            return Stream();
        };

        var ficc = FunctionInvocation.Wrap(fake, new ToolSettings(), CreateInvoker());
        ficc.FunctionInvoker = (context, ct) =>
        {
            var messages = context.Messages.ToList();
            int start = messages.Count;
            while (start > 0 && messages[start - 1].Role == ChatRole.Assistant) start--;
            var batch = messages.Skip(start)
                .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
                .Where(c => !c.InformationalOnly)
                .ToList();
            lock (_lock)
            {
                observed.Add((context.FunctionCallIndex, batch.FindIndex(c => c.CallId == context.CallContent.CallId),
                    context.FunctionCallIndex < batch.Count && ReferenceEquals(batch[context.FunctionCallIndex], context.CallContent)));
            }
            return new ValueTask<object?>("ok");
        };

        await RunAsync(ficc, tools, () => []);

        Assert.Equal(3, observed.Count);
        Assert.All(observed, o =>
        {
            Assert.Equal(o.Index, o.Found);
            Assert.True(o.SameObject, $"call at index {o.Index} is not the same object as in context.Messages");
        });
    }

    [Fact]
    public async Task CallsNotInMessages_UseFallbackLock_AndNeverInterleave()
    {
        var write = Tool("Write", "write");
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
    public async Task DroppedPrecedingCall_EnterAsyncTimesOut_ThrowsTimeoutException()
    {
        var write = Tool("Write", "write");
        var sequencer = new WriteSequencer(TimeSpan.FromMilliseconds(50));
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

        // c0 was never invoked. c1 awaits c0 and times out.
        await Assert.ThrowsAsync<TimeoutException>(() => sequencer.EnterAsync(context1, CancellationToken.None));
    }

    [Fact]
    public async Task DroppedPrecedingCall_EnterAsyncTimeout_ReleasesSlotForSubsequentCall()
    {
        var write = Tool("Write", "write");
        var sequencer = new WriteSequencer(TimeSpan.FromMilliseconds(50));
        var c0 = Call("c0", "Write", "A");
        var c1 = Call("c1", "Write", "B");
        var c2 = Call("c2", "Write", "C");
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [c0, c1, c2]) };
        var options = new ChatOptions { Tools = [write] };

        FunctionInvocationContext Context(FunctionCallContent call, int index) => new()
        {
            Function = write,
            Arguments = new AIFunctionArguments(call.Arguments),
            CallContent = call,
            Messages = messages,
            Options = options,
            FunctionCallIndex = index,
            FunctionCount = 3
        };

        // c0 is not completed. c1 times out waiting for c0.
        await Assert.ThrowsAsync<TimeoutException>(() => sequencer.EnterAsync(Context(c1, 1), CancellationToken.None));

        // Now complete c0.
        using (await sequencer.EnterAsync(Context(c0, 0), CancellationToken.None))
        {
        }

        // c2 should now be able to enter immediately because c1's completion slot was released upon timeout,
        // so c2 is not blocked waiting for c1.
        using var c2Release = await sequencer.EnterAsync(Context(c2, 2), CancellationToken.None, TimeSpan.FromSeconds(5));
        Assert.NotNull(c2Release);
    }

    [Fact]
    public async Task ToolInvoker_DroppedPrecedingCall_ReturnsTimedOutError()
    {
        var write = Tool("Write", "write");
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(TimeoutSeconds: 1));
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

    [Fact]
    public async Task FallbackLock_WhenLockHeld_TimesOutAndThrows()
    {
        var write = Tool("Write", "write");
        var sequencer = new WriteSequencer(TimeSpan.FromMilliseconds(50));

        FunctionInvocationContext Context(string callId, string id) => new()
        {
            Function = write,
            Arguments = new AIFunctionArguments(new Dictionary<string, object?> { ["id"] = id }),
            CallContent = new FunctionCallContent(callId, "Write", new Dictionary<string, object?> { ["id"] = id })
        };

        using var first = await sequencer.EnterAsync(Context("x0", "A"), CancellationToken.None);

        // Second call not in messages tries to acquire fallback lock while first holds it.
        await Assert.ThrowsAsync<TimeoutException>(() => sequencer.EnterAsync(Context("x1", "B"), CancellationToken.None));
    }

    [Fact]
    public void ToolInvoker_SupportsSequencerInjection()
    {
        var customSequencer = new WriteSequencer(TimeSpan.FromSeconds(15));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), sequencer: customSequencer);

        Assert.Same(customSequencer, invoker.Sequencer);
        Assert.Equal(TimeSpan.FromSeconds(15), invoker.Sequencer.DefaultTimeout);
    }

    [Fact]
    public async Task ToolInvoker_InjectedSequencerTimeout_EnforcedWithoutBeingOverridden()
    {
        var write = Tool("Write", "write");
        // Sequencer has 50ms timeout, while ToolSettings has 120s timeout.
        var customSequencer = new WriteSequencer(TimeSpan.FromMilliseconds(50));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(TimeoutSeconds: 120), sequencer: customSequencer);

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

        // c0 was never invoked; c1 should time out in ~50ms according to customSequencer, NOT 120s.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await invoker.InvokeAsync(context1, CancellationToken.None);
        sw.Stop();

        Assert.Equal("error: timed out after 120s", result);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Expected fast timeout around 50ms, took {sw.ElapsedMilliseconds}ms");
        Assert.DoesNotContain("start:B", _events);
    }

    [Fact]
    public async Task IntermediateDroppedCall_C0Succeeds_C1Dropped_C2TimesOutWaitingForC1()
    {
        var write = Tool("Write", "write");
        var sequencer = new WriteSequencer(TimeSpan.FromMilliseconds(50));
        var c0 = Call("c0", "Write", "A");
        var c1 = Call("c1", "Write", "B");
        var c2 = Call("c2", "Write", "C");
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [c0, c1, c2]) };
        var options = new ChatOptions { Tools = [write] };

        FunctionInvocationContext Context(FunctionCallContent call, int index) => new()
        {
            Function = write,
            Arguments = new AIFunctionArguments(call.Arguments),
            CallContent = call,
            Messages = messages,
            Options = options,
            FunctionCallIndex = index,
            FunctionCount = 3
        };

        // c0 runs normally and completes.
        using (await sequencer.EnterAsync(Context(c0, 0), CancellationToken.None))
        {
        }

        // c1 is dropped (never invoked).
        // c2 waits for its turn: c0 is done, but c1 is dropped, so c2 times out waiting for c1.
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => sequencer.EnterAsync(Context(c2, 2), CancellationToken.None));
        Assert.Contains("c1", ex.Message);
        Assert.Contains("index 1", ex.Message);
    }

    [Fact]
    public async Task FallbackLock_AfterTimeout_CanBeReusedWhenLockReleased()
    {
        var write = Tool("Write", "write");
        var sequencer = new WriteSequencer(TimeSpan.FromMilliseconds(50));

        FunctionInvocationContext Context(string callId, string id) => new()
        {
            Function = write,
            Arguments = new AIFunctionArguments(new Dictionary<string, object?> { ["id"] = id }),
            CallContent = new FunctionCallContent(callId, "Write", new Dictionary<string, object?> { ["id"] = id })
        };

        // x0 acquires fallback lock.
        var first = await sequencer.EnterAsync(Context("x0", "A"), CancellationToken.None);

        // x1 tries to acquire while x0 holds it -> times out.
        await Assert.ThrowsAsync<TimeoutException>(() => sequencer.EnterAsync(Context("x1", "B"), CancellationToken.None));

        // x0 finishes and releases fallback lock.
        first.Dispose();

        // x2 should now successfully acquire the fallback lock without error.
        using var third = await sequencer.EnterAsync(Context("x2", "C"), CancellationToken.None, TimeSpan.FromSeconds(5));
        Assert.NotNull(third);
    }

    [Fact]
    public async Task FiccStreaming_WithDroppedCall_SubsequentCallsTimeOutCleanly()
    {
        var tools = new List<AITool> { Tool("Write", "write") };
        var sequencer = new WriteSequencer(TimeSpan.FromMilliseconds(50));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(TimeoutSeconds: 1), sequencer: sequencer);

        FunctionCallContent[] Batch() => [Call("c0", "Write", "A"), Call("c1", "Write", "B")];

        var fake = new ScriptedChatClient();
        int req = 0;
        fake.OnGetStreamingResponse = (_, _) =>
        {
            int n = Interlocked.Increment(ref req);
            async IAsyncEnumerable<ChatResponseUpdate> Stream()
            {
                await Task.Yield();
                yield return n == 1
                    ? new ChatResponseUpdate(ChatRole.Assistant, [.. Batch()])
                    : new ChatResponseUpdate(ChatRole.Assistant, "done");
            }
            return Stream();
        };

        var ficc = FunctionInvocation.Wrap(fake, new ToolSettings(), invoker);

        // Simulate c0 being dropped: intercept FunctionInvoker so c0 is never invoked through invoker.
        var originalInvoker = ficc.FunctionInvoker!;
        ficc.FunctionInvoker = (context, ct) =>
        {
            if (context.CallContent?.CallId == "c0")
            {
                // Return dummy result without calling invoker (so WriteSequencer never receives c0).
                return new ValueTask<object?>("dropped c0");
            }
            return originalInvoker(context, ct);
        };

        var results = await RunAsync(ficc, tools, Batch);

        // c0 returned the dropped stub; c1 timed out waiting for c0.
        Assert.Equal(2, results.Count);
        var c1Result = results.FirstOrDefault(r => r.CallId == "c1");
        Assert.NotNull(c1Result);
        Assert.Equal("error: timed out after 1s", c1Result.Result as string);
    }

    [Fact]
    public async Task WriteSequencer_NegativeTimeout_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WriteSequencer(TimeSpan.FromSeconds(-5)));

        var sequencer = new WriteSequencer();
        var context = new FunctionInvocationContext { Function = Tool("Write", "write") };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            sequencer.EnterAsync(context, CancellationToken.None, TimeSpan.FromSeconds(-10)));

        // Infinite TimeSpan is allowed and should not throw on creation.
        var infiniteSequencer = new WriteSequencer(Timeout.InfiniteTimeSpan);
        Assert.Equal(Timeout.InfiniteTimeSpan, infiniteSequencer.DefaultTimeout);
    }
}
