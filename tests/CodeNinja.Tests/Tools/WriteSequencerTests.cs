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
}
