using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Mcp;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tests.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Tools;

/// <summary>
/// AD-7: the tool-call choke point. Every failure is an <c>error:</c> or <c>tool call blocked:</c> result: schema
/// validation, timeouts and cancellation, the mode gate, PreToolUse/PostToolUse hooks, truncation and spilling, plan
/// writes, the call events and the loop limit.
/// </summary>
public sealed class ToolInvokerTests : IDisposable
{
    private const string EmptyObjectSchema = """{"type":"object","properties":{},"additionalProperties":false}""";
    private const string Blocked = "tool call blocked:";

    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-invoker-" + Guid.NewGuid().ToString("N"));

    private readonly string _bashRoot = Directory.CreateTempSubdirectory("cn-invoker-bash-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_sessionFolder)) Directory.Delete(_sessionFolder, recursive: true);
        if (Directory.Exists(_bashRoot)) Directory.Delete(_bashRoot, recursive: true);
    }

    // Where the invokers of session "sess-1" spill truncated output.
    private string SpillFolder => Path.Combine(_sessionFolder, "sess-1.spill");

    private ToolInvoker CreateInvoker(int maxResultChars = 10000, int timeoutSeconds = 120) =>
        new(_sessionFolder, "sess-1", new ToolSettings(MaxResultChars: maxResultChars, TimeoutSeconds: timeoutSeconds), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance);

    private ToolInvoker HookedInvoker(HookSettings settings, IHookProcessExecutor executor, AgentMode mode = AgentMode.Edit) =>
        new(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, new ModeGate(_bashRoot) { Mode = mode }, new HookRunner(settings, executor, NullLogger<HookRunner>.Instance));

    private static FunctionInvocationContext Context(AIFunction function, string callId, IDictionary<string, object?>? args = null) =>
        new()
        {
            Function = function,
            Arguments = new AIFunctionArguments(args ?? new Dictionary<string, object?>()),
            CallContent = new FunctionCallContent(callId, function.Name, args)
        };

    private static ToolFunction Tool(string name, Func<AIFunctionArguments, CancellationToken, Task<string>> handler, string schema = EmptyObjectSchema) =>
        new(name, name + " tool", schema, ToolAccess.Read, handler);

    private static ToolFunction BashMock(Func<AIFunctionArguments, CancellationToken, Task<string>> handler) =>
        new("Bash", "Bash tool", """{"type":"object","properties":{"command":{"type":"string"},"timeout":{"type":"integer"}}}""", ToolAccess.Exec, handler);

    private static Dictionary<string, object?> Command(string command) => new() { ["command"] = command };

    private static Dictionary<string, object?> JsonArgs(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
    }

    private sealed class MockHookProcessExecutor : IHookProcessExecutor
    {
        public Func<string, string, string, int?, CancellationToken, Task<HookProcessOutput>>? Handler { get; set; }
        public List<(string Command, string Cwd, string StdinPayload, int? Timeout)> Invocations { get; } = new();

        public async Task<HookProcessOutput> ExecuteAsync(
            string command,
            string cwd,
            string stdinPayload,
            int? timeoutSeconds,
            CancellationToken cancellationToken = default)
        {
            lock (Invocations)
            {
                Invocations.Add((command, cwd, stdinPayload, timeoutSeconds));
            }

            if (Handler != null)
            {
                return await Handler(command, cwd, stdinPayload, timeoutSeconds, cancellationToken);
            }

            return new HookProcessOutput(0, "{}", string.Empty, false, TimeSpan.FromMilliseconds(10));
        }
    }

    /// <summary>A hook executor whose every hook prints <paramref name="stdout"/> for the command it runs.</summary>
    private static MockHookProcessExecutor HookOutput(Func<string, object> stdout) => new()
    {
        Handler = (command, _, _, _, _) =>
            Task.FromResult(new HookProcessOutput(0, JsonSerializer.Serialize(stdout(command), TestJson.Options), string.Empty, false, TimeSpan.Zero))
    };

    [Theory]
    [InlineData("allowed", true)]
    [InlineData("denied", false)]
    [InlineData("hook error", false)]
    [InlineData("execution exception", false)]
    [InlineData("substituted", false)]
    public async Task AfterPolicy_SettlesOnceForTheActualPostHookOutcome(string scenario, bool allowed)
    {
        List<bool> decisions = [];
        var registered = false;
        var postSawPendingCallback = false;
        var hookCouldRegister = false;
        var tool = new ToolFunction("Probe", "probe", EmptyObjectSchema, ToolAccess.Read, async (_, _) =>
        {
            await Task.Yield();
            registered = ToolInvoker.AfterPolicy(decisions.Add);
            if (scenario == "execution exception") throw new InvalidOperationException("handler failed");
            return "error: ordinary failed build";
        }, invocationCompleted: (_, _) =>
        {
            if (scenario == "substituted") throw new InvalidOperationException("replacement result");
        });
        var hooks = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) =>
            {
                postSawPendingCallback = decisions.Count == 0;
                hookCouldRegister = ToolInvoker.AfterPolicy(_ => { });
                return scenario switch
                {
                    "denied" => Task.FromResult(new HookProcessOutput(2, "", "denied by post hook", false, TimeSpan.Zero)),
                    "hook error" => throw new InvalidOperationException("executor error"),
                    _ => Task.FromResult(new HookProcessOutput(0, """{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"still allowed"}}""", "", false, TimeSpan.Zero))
                };
            }
        };
        var invoker = HookedInvoker(new HookSettings(PostToolUse: [new("Probe", [new(Command: "post")])]), hooks);

        var result = Assert.IsType<string>(await invoker.InvokeAsync(Context(tool, "c1"), CancellationToken.None));

        Assert.True(registered);
        Assert.Equal(allowed, Assert.Single(decisions));
        Assert.False(hookCouldRegister);
        Assert.Equal(scenario != "execution exception", postSawPendingCallback);
        if (allowed) Assert.Contains("still allowed", result);
        if (scenario == "substituted") Assert.Equal("error: replacement result", result);
    }

    [Fact]
    public async Task AfterPolicy_ConcurrentInvocationsWithSameIdDoNotShareDecisions()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<bool> first = [];
        List<bool> second = [];
        var allowed = Tool("Allowed", async (_, _) =>
        {
            Assert.True(ToolInvoker.AfterPolicy(first.Add));
            entered.TrySetResult();
            await release.Task;
            return "ok";
        });
        var denied = Tool("Denied", (_, _) =>
        {
            Assert.True(ToolInvoker.AfterPolicy(second.Add));
            return Task.FromResult("ok");
        });
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(2, "", "denied", false, TimeSpan.Zero))
        };
        var invoker = HookedInvoker(new HookSettings(PostToolUse: [new("Denied", [new(Command: "post")])]), mock);
        var pending = invoker.InvokeAsync(Context(allowed, "shared-id"), CancellationToken.None).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await invoker.InvokeAsync(Context(denied, "shared-id"), CancellationToken.None);
            Assert.Empty(first);
            Assert.Equal([false], second);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal("ok", await pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal([true], first);
        Assert.Equal([false], second);
    }

    [Fact]
    public async Task AfterPolicy_CanceledCallDropsItsRegistrationScopeBeforeLateHandlerReturns()
    {
        Assert.False(ToolInvoker.AfterPolicy(_ => { }));
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateRegistration = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<bool> decisions = [];
        var tool = Tool("Abandoned", async (_, _) =>
        {
            Assert.True(ToolInvoker.AfterPolicy(decisions.Add));
            entered.TrySetResult();
            await release.Task;
            lateRegistration.TrySetResult(ToolInvoker.AfterPolicy(decisions.Add));
            return "ok";
        });
        var call = CreateInvoker().InvokeAsync(Context(tool, "same"), cts.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cts.Cancel();
            Assert.Equal("error: canceled", await call.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal([false], decisions);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.False(await lateRegistration.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal([false], decisions);
    }

    [Fact]
    public async Task Ficc_InvalidArgs_Throwing_AndTimeout_AllBecomeErrorResults_TurnCompletes()
    {
        // AC: FICC drives a scripted model; each failure becomes an `error:` result and the turn finishes.
        var read = ReadTool.Create();
        var boom = Tool("Boom", (_, _) => throw new InvalidOperationException("kaboom"));
        var slow = Tool("Slow", async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return "late"; });
        IReadOnlyList<AITool> tools = PromptAssembler.BuildToolsParameter([read, boom, slow]);

        var model = new ScriptedChatClient();
        int request = 0;
        model.OnGetStreamingResponse = (_, _) => Stream(Interlocked.Increment(ref request));

        static async IAsyncEnumerable<ChatResponseUpdate> Stream(int req)
        {
            await Task.Yield();
            if (req == 1)
            {
                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    Contents =
                    [
                        new FunctionCallContent("c_read", "Read", new Dictionary<string, object?>()),
                        new FunctionCallContent("c_boom", "Boom", new Dictionary<string, object?>()),
                        new FunctionCallContent("c_slow", "Slow", new Dictionary<string, object?>())
                    ]
                };
            }
            else
            {
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("final answer")] };
            }
        }

        var settings = new ToolSettings(TimeoutSeconds: 1);
        var client = FunctionInvocation.Wrap(model, settings, new ToolInvoker(_sessionFolder, "sess-1", settings, new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance));
        var session = new CodeNinja.Session.Session("/tmp/repo", new Profile(Model: "m"));
        var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter());

        var result = await new TurnLoop(session, client, terminal, tools).RunTurnAsync("go", new ChatMessage(ChatRole.System, "sys"));

        Assert.True(result.IsSuccess, result.Error?.ToString());
        Assert.Equal("final answer", result.AssistantMessage!.Text);

        var toolMessage = session.Transcript.Single(m => m.Role == ChatRole.Tool);
        var results = toolMessage.Contents.OfType<FunctionResultContent>().ToList();
        Assert.Equal(["c_read", "c_boom", "c_slow"], results.Select(r => r.CallId));
        Assert.All(results, r => Assert.StartsWith("error:", r.Result as string));
        Assert.StartsWith("error: invalid arguments for Read:", results[0].Result as string);
        Assert.Equal("error: kaboom", results[1].Result);
        Assert.Equal("error: timed out after 1s", results[2].Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbortedToolBatch_RecoversOnlySteersWithoutCommittedResults(bool partialCommit)
    {
        var delivered = new List<long>();
        var inbox = new MidTurnInbox(steerDelivered: input => delivered.Add(input.Id));
        var invoker = CreateInvoker();
        invoker.ResultSuffixWithSteers = token =>
        {
            var batch = inbox.TakeSteers(token);
            return (Repl.FormatSteerBlock(batch!.Inputs), batch);
        };
        var tool = Tool("Probe", (_, _) => Task.FromResult("ok"));
        var first = Context(tool, "a");
        var second = Context(tool, "b");
        var outputs = new List<object?>();

        // The invoker has run both calls, but the result stream ends before it yields one or both.
        async IAsyncEnumerable<ChatResponseUpdate> Abort()
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [first.CallContent, second.CallContent]);
            inbox.Enqueue(new(MidTurnInputKind.Steer, "  first\nline  "));
            inbox.Enqueue(new(MidTurnInputKind.FollowUp, "next"));
            inbox.Enqueue(new(MidTurnInputKind.Steer, "duplicate"));
            outputs.Add(await invoker.InvokeAsync(first, CancellationToken.None));
            inbox.Enqueue(new(MidTurnInputKind.FollowUp, "later"));
            inbox.Enqueue(new(MidTurnInputKind.Steer, "duplicate"));
            outputs.Add(await invoker.InvokeAsync(second, CancellationToken.None));
            inbox.Enqueue(new(MidTurnInputKind.Steer, "pending"));
            if (partialCommit)
            {
                yield return new ChatResponseUpdate(ChatRole.Tool, [new FunctionResultContent("b", outputs[1])]);
                throw new IOException("stream failed");
            }
            throw new OperationCanceledException();
        }

        var client = new ScriptedChatClient { OnGetStreamingResponse = (_, _) => Abort() };
        var session = new CodeNinja.Session.Session(_bashRoot, new Profile(Model: "m"));
        using var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter());
        var result = await new TurnLoop(session, client, terminal, [tool], invoker).RunTurnAsync("go", new ChatMessage(ChatRole.System, "sys"));
        Assert.False(result.IsSuccess);
        Assert.Equal(!partialCommit, result.IsCanceled);
        Assert.Equal(2, outputs.Count);
        Assert.All(outputs, output => Assert.Contains("duplicate", Assert.IsType<string>(output)));
        Assert.Equal(partialCommit ? ["duplicate"] : Array.Empty<string>(), session.Transcript.SelectMany(PromptProvenance.GetSteers));
        Assert.Equal(partialCommit ? [5L] : Array.Empty<long>(), delivered);

        inbox.SaveDrafts();
        Assert.Equal("  first\nline  ", inbox.TakeDraft()?.Text);
        Assert.Equal("next", inbox.TakeDraft()?.Text);
        Assert.Equal(3, inbox.TakeDraft()?.Id);
        Assert.Equal("later", inbox.TakeDraft()?.Text);
        if (!partialCommit) Assert.Equal(5, inbox.TakeDraft()?.Id);
        Assert.Equal("pending", inbox.TakeDraft()?.Text);
        Assert.Null(inbox.TakeDraft());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreparingResultSteers_CanBeRetriedUntilTheTranscriptIsCommitted(bool partialRetry)
    {
        var delivered = new List<long>();
        var inbox = new MidTurnInbox(steerDelivered: input => delivered.Add(input.Id));
        var invoker = CreateInvoker();
        invoker.ResultSuffixWithSteers = token => ("suffix", inbox.TakeSteers(token));
        var tool = Tool("Probe", (_, _) => Task.FromResult("ok"));
        inbox.Enqueue(new(MidTurnInputKind.Steer, "first"));
        await invoker.InvokeAsync(Context(tool, "b"), CancellationToken.None);
        inbox.Enqueue(new(MidTurnInputKind.Steer, "second"));
        await invoker.InvokeAsync(Context(tool, "a"), CancellationToken.None);
        Assert.Null(inbox.WithdrawNewest());

        // The first save fails. Retry either both results in reverse order or only the result for a.
        Assert.Equal(["first", "second"], invoker.PrepareResultSteers(["a", "b"]).Inputs);
        var retry = invoker.PrepareResultSteers(partialRetry ? ["a"] : ["a", "b"]);
        Assert.Equal(partialRetry ? new[] { "second" } : ["first", "second"], retry.Inputs);
        Assert.Empty(delivered);
        retry.Commit!();
        retry.Commit();
        invoker.RestoreUncommittedResultSteers();
        Assert.Equal(partialRetry ? new[] { 2L } : [1L, 2L], delivered);
        if (partialRetry) Assert.Equal("first", inbox.WithdrawNewest()?.Text);
        Assert.Null(inbox.WithdrawNewest());
        Assert.Empty(invoker.PrepareResultSteers(["a", "b"]).Inputs);
    }

    // The arguments are checked against the tool's schema before it runs: a missing property, a wrong type and an enum
    // mismatch each give a one-line error that names the property or the allowed values.
    [Theory]
    [InlineData("""{}""", "file_path", null)]
    [InlineData("""{"file_path":42}""", "/file_path: ", null)]
    [InlineData("""{"file_path":"a.txt","mode":"c"}""", "/mode: ", "[\"a\",\"b\"]")]
    public async Task SchemaFailure_MissingRequired_ReturnsErrorAndDoesNotInvoke(string argumentsJson, string named, string? allowed)
    {
        bool invoked = false;
        var probe = Tool("Probe", (_, _) => { invoked = true; return Task.FromResult("x"); },
            """{"type":"object","properties":{"file_path":{"type":"string"},"mode":{"type":"string","enum":["a","b"]}},"required":["file_path"]}""");

        var result = await CreateInvoker().InvokeAsync(Context(probe, "c1", JsonArgs(argumentsJson)), CancellationToken.None);

        string text = Assert.IsType<string>(result);
        Assert.StartsWith("error: invalid arguments for Probe: ", text);
        Assert.Contains(named, text);
        if (allowed != null) Assert.EndsWith(allowed, text);
        Assert.DoesNotContain("\n", text);
        Assert.False(invoked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToolTimesOut_ReturnsTimedOutError(bool ignoringItsToken)
    {
        var slow = Tool("Slow", async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ignoringItsToken ? CancellationToken.None : ct);
            return "late";
        });

        var result = await CreateInvoker(timeoutSeconds: 1).InvokeAsync(Context(slow, "c1"), CancellationToken.None);

        Assert.Equal("error: timed out after 1s", result);
    }

    [Fact]
    public async Task ManagedToolCancellationWaitsForCleanupBeforeReturning()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cleanedUp = false;
        var managed = new ToolFunction("Managed", "d", EmptyObjectSchema, ToolAccess.Read, async (_, token) =>
        {
            try
            {
                started.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "unused";
            }
            finally
            {
                cleanupStarted.SetResult();
                await releaseCleanup.Task;
                cleanedUp = true;
            }
        }, managesOwnTimeout: true);
        using var cancel = new CancellationTokenSource();
        var call = CreateInvoker().InvokeAsync(Context(managed, "managed"), cancel.Token).AsTask();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancel.Cancel();
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(call.IsCompleted);
            Assert.False(cleanedUp);
        }
        finally { releaseCleanup.TrySetResult(); }
        Assert.Equal("error: canceled", await call.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(cleanedUp);
    }

    [Fact]
    public async Task Invoker_Canceled_ReturnsCanceledError_AndTreeIsKilled()
    {
        using var cts = new CancellationTokenSource();
        var call = CreateInvoker().InvokeAsync(Context(new BashTool(_bashRoot, null).Create(), "c1",
            Command(ShellTimeoutTests.Child)), cts.Token).AsTask();
        int pid;
        try
        {
            pid = await BashToolTests.ReadPidAsync(_bashRoot, "pid");
            Assert.True(BashToolTests.IsAlive(pid), $"child {pid} exited before cancellation");
        }
        finally
        {
            cts.Cancel();
            Assert.Equal("error: canceled", await call);
        }
        await BashToolTests.AssertGoneAsync(pid);
    }

    [Fact]
    public async Task Invoker_BashTimeoutLongerThanGenericTimeout_IsNotPreempted()
    {
        var args = new Dictionary<string, object?> { ["command"] = "sleep 1.2; echo done", ["timeout"] = 10000 };

        var result = await CreateInvoker(timeoutSeconds: 1).InvokeAsync(Context(new BashTool(_bashRoot, null).Create(), "c1", args), CancellationToken.None);

        Assert.Equal("done\nexit code: 0", result);
    }

    [Fact]
    public async Task OversizeOutput_TruncatedWithMarker_AndSpilledToSessionFolder()
    {
        string big = new string('a', 50) + new string('b', 50);
        string again = new string('c', 100);
        var outputs = new Queue<string>(["tiny", big, again]);
        var tool = Tool("Big", (_, _) => Task.FromResult(outputs.Dequeue()));
        var invoker = CreateInvoker(maxResultChars: 40);

        // Output within the limit is returned as it is, and nothing is spilled.
        Assert.Equal("tiny", await invoker.InvokeAsync(Context(tool, "call_9"), CancellationToken.None));
        Assert.False(Directory.Exists(_sessionFolder));

        var result = Assert.IsType<string>(await invoker.InvokeAsync(Context(tool, "call_9"), CancellationToken.None));

        string spillPath = Path.Combine(SpillFolder, "call_9.txt");
        Assert.StartsWith(new string('a', 40) + "\n[output truncated", result);
        Assert.Contains(spillPath, result);
        Assert.Equal(big, File.ReadAllText(spillPath));

        // The same call id again (ids are only unique per provider) gets its own spill file and leaves the first one.
        var repeated = Assert.IsType<string>(await invoker.InvokeAsync(Context(tool, "call_9"), CancellationToken.None));

        Assert.Equal(big, File.ReadAllText(spillPath));
        string second = Assert.Single(Directory.GetFiles(SpillFolder), path => path != spillPath);
        Assert.Contains(second, repeated);
        Assert.Equal(again, File.ReadAllText(second));
    }

    [Theory]
    [InlineData(1, "🐦🐦", "")]
    [InlineData(4, "abc🐦xyz", "abc")]
    [InlineData(5, "abc🐦xyz", "abc🐦")]
    public async Task HeadTruncation_KeepsWholeSurrogatePairsAndReportsActualLength(int max, string body, string expected)
    {
        var tool = Tool("Big", (_, _) => Task.FromResult(body));
        var invoker = CreateInvoker(maxResultChars: max);

        var result = Assert.IsType<string>(await invoker.InvokeAsync(Context(tool, "unicode"), CancellationToken.None));

        Assert.StartsWith($"{expected}\n[output truncated: showing {expected.Length} of {body.Length} characters;", result);
        Assert.Equal(body, File.ReadAllText(Path.Combine(SpillFolder, "unicode.txt")));
    }

    [Fact]
    public async Task HeadAndTailTruncation_KeepsLeadingAndTrailingSlicesWithExitCode_AndPreservesErrorPrefix()
    {
        // Both shell tools request HeadAndTail truncation so trailing failures and exit codes stay visible.
        Assert.Equal(ToolTruncation.HeadAndTail, new BashTool(_bashRoot, null).Create().Truncation);
        Assert.Equal(ToolTruncation.HeadAndTail, new PowerShellTool(_bashRoot, null).Create().Truncation);

        string body = "HEAD-START\n" + new string('m', 120) + "\nFAILED LoginTest\nexit code: 1";
        var shellLike = new ToolFunction(
            "Bash",
            "shell",
            """{"type":"object","properties":{}}""",
            ToolAccess.Exec,
            (_, _) => Task.FromResult(body),
            truncation: ToolTruncation.HeadAndTail);
        var invoker = CreateInvoker(maxResultChars: 50);

        var result = Assert.IsType<string>(await invoker.InvokeAsync(Context(shellLike, "sh_1"), CancellationToken.None));

        string spillPath = Path.Combine(SpillFolder, "sh_1.txt");
        Assert.StartsWith(body[..10] + "\n[output truncated: showing first 10 and last 40 of " + body.Length + " characters; full output saved to " + spillPath + "]\n", result);
        Assert.EndsWith("FAILED LoginTest\nexit code: 1", result);
        Assert.Equal(body, File.ReadAllText(spillPath));

        // A timed-out shell call keeps its leading "error: timed out ..." line intact and still reports Failed.
        string timedOut = "error: timed out after 120s\n" + new string('x', 200) + "\nLAST-PARTIAL-LINE";
        var timedOutTool = new ToolFunction(
            "Bash",
            "shell",
            """{"type":"object","properties":{}}""",
            ToolAccess.Exec,
            (_, _) => Task.FromResult(timedOut),
            truncation: ToolTruncation.HeadAndTail);
        ToolCallOutcome? observedOutcome = null;
        invoker.CallCompleted += completed => observedOutcome = completed.Outcome;

        var timedOutResult = Assert.IsType<string>(await invoker.InvokeAsync(Context(timedOutTool, "sh_2"), CancellationToken.None));

        Assert.StartsWith("error: timed out after 120s", timedOutResult);
        Assert.EndsWith("LAST-PARTIAL-LINE", timedOutResult);
        Assert.Contains("[output truncated: showing first ", timedOutResult);
        Assert.Equal(ToolCallOutcome.Failed, observedOutcome);
    }

    [Fact]
    public async Task ReadWithFull_OverMaxResultChars_IsNeitherCutNorSpilled_ButWithoutFullStillIs()
    {
        string longLine = string.Concat(Enumerable.Range(0, 1500).Select(i => $"word{i:D5} "));
        string oneLine = Path.Combine(_bashRoot, "one-line.txt");
        File.WriteAllText(oneLine, longLine + "\n");
        var lines = Enumerable.Range(1, 400).Select(i => $"line {i:D4} ".PadRight(40, '.')).ToList();
        string large = Path.Combine(_bashRoot, "large.txt");
        File.WriteAllLines(large, lines);
        var read = ReadTool.Create();
        var invoker = CreateInvoker();

        Assert.Equal("     1\t" + longLine + "\n", await invoker.InvokeAsync(
            Context(read, "full_line", new Dictionary<string, object?> { ["file_path"] = oneLine, ["full"] = true }), CancellationToken.None));
        var whole = Assert.IsType<string>(await invoker.InvokeAsync(
            Context(read, "full_file", new Dictionary<string, object?> { ["file_path"] = large, ["full"] = true }), CancellationToken.None));
        Assert.True(whole.Length > 10000);
        Assert.Equal(lines.Select((line, i) => $"{i + 1,6}\t{line}"), whole.TrimEnd('\n').Split('\n'));

        // As a model sends it, full is a JSON true.
        Assert.Equal(whole, await invoker.InvokeAsync(
            Context(read, "json_full", JsonArgs($$"""{"file_path": {{JsonSerializer.Serialize(large, TestJson.Options)}}, "full": true}""")), CancellationToken.None));

        // Over tools.read.maxFullChars, a full read is an error with nothing spilled.
        var refused = Assert.IsType<string>(await CreateInvoker().InvokeAsync(
            Context(ReadTool.Create(maxFullChars: 12000), "too_long", new Dictionary<string, object?> { ["file_path"] = large, ["full"] = true }), CancellationToken.None));
        Assert.StartsWith("error:", refused);
        Assert.Contains("tools.read.maxFullChars", refused);
        Assert.False(Directory.Exists(SpillFolder));

        // Without full, or with full: false, the result is cut to tools.maxResultChars and spilled.
        foreach (var (callId, args) in new[]
                 {
                     ("plain", new Dictionary<string, object?> { ["file_path"] = large }),
                     ("not_full", new Dictionary<string, object?> { ["file_path"] = large, ["full"] = false })
                 })
        {
            var cut = Assert.IsType<string>(await invoker.InvokeAsync(Context(read, callId, args), CancellationToken.None));
            Assert.Contains("\n[output truncated: showing 10000 of", cut);
            Assert.Equal(whole, File.ReadAllText(Path.Combine(SpillFolder, callId + ".txt")));
        }
    }

    [Fact]
    public async Task ReadWithFull_PostToolUseHookAndModelGetTheWholeLine()
    {
        string longLine = string.Concat(Enumerable.Range(0, 1500).Select(i => $"word{i:D5} "));
        string file = Path.Combine(_bashRoot, "one-line.txt");
        File.WriteAllText(file, longLine + "\n");
        var mock = HookOutput(_ => new { additionalContext = "context" });
        var invoker = HookedInvoker(new HookSettings(PostToolUse: [new(Matcher: "Read", Hooks: [new(Command: "post.sh")])]), mock);

        var result = await invoker.InvokeAsync(Context(ReadTool.Create(), "c1", new Dictionary<string, object?> { ["file_path"] = file, ["full"] = true }), CancellationToken.None);

        Assert.Equal("     1\t" + longLine + "\ncontext", result);
        using var post = JsonDocument.Parse(Assert.Single(mock.Invocations).StdinPayload);
        Assert.Equal("     1\t" + longLine + "\n", post.RootElement.GetProperty("tool_response").GetString());
        Assert.False(Directory.Exists(SpillFolder));
    }

    [Fact]
    public async Task Gate_BlockedCall_ToolNotInvoked_ReturnsGateError()
    {
        bool invoked = false;
        var write = new ToolFunction("Write", "w", WriteTool.Create().JsonSchema.GetRawText(), ToolAccess.Write,
            (_, _) => { invoked = true; return Task.FromResult("x"); }, ["file_path"]);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, new ModeGate(_bashRoot) { Mode = AgentMode.Ask });
        var args = new Dictionary<string, object?> { ["file_path"] = Path.Combine(_bashRoot, "a.txt"), ["content"] = "x" };

        var result = await invoker.InvokeAsync(Context(write, "c1", args), CancellationToken.None);

        Assert.StartsWith(Blocked, Assert.IsType<string>(result));
        Assert.False(invoked);
    }

    [Fact]
    public async Task PlanWritten_RaisedOnlyAfterSuccessfulPlanModeWriteInScope()
    {
        string plan = Path.Combine(_bashRoot, ".agents", "plans", "x.md");
        var gate = new ModeGate(_bashRoot) { Mode = AgentMode.Plan };
        // PostToolUse blocks the "Blocked" tool's calls only.
        var hooks = new HookRunner(new HookSettings(PostToolUse: [new("Blocked", [new(Command: "post")])]), new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(2, string.Empty, "PostToolUse block", false, TimeSpan.Zero))
        }, NullLogger<HookRunner>.Instance);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, gate, hooks);
        var raised = new List<string>();
        invoker.PlanWritten += raised.Add;

        static Dictionary<string, object?> WriteArgs(string path) => new() { ["file_path"] = path, ["content"] = "x" };
        static ToolFunction PlanTool(string name, Func<AIFunctionArguments, CancellationToken, Task<string>> handler) =>
            new(name, name, """{"type":"object"}""", ToolAccess.Write, handler, ["file_path"]);

        // Blocked (outside scope), error: results, throwing tools and a write that PostToolUse blocks are not reported.
        await invoker.InvokeAsync(Context(WriteTool.Create(), "c1", WriteArgs(Path.Combine(_bashRoot, "a.txt"))), CancellationToken.None);
        await invoker.InvokeAsync(Context(EditTool.Create(), "c2",
            new Dictionary<string, object?> { ["file_path"] = plan, ["old_string"] = "a", ["new_string"] = "b" }), CancellationToken.None);
        await invoker.InvokeAsync(Context(PlanTool("Err", (_, _) => Task.FromResult("error: nope")), "c3", WriteArgs(plan)), CancellationToken.None);
        await invoker.InvokeAsync(Context(PlanTool("Throw", (_, _) => throw new IOException("disk")), "c4", WriteArgs(plan)), CancellationToken.None);
        Assert.Contains("PostToolUse block", Assert.IsType<string>(await invoker.InvokeAsync(
            Context(PlanTool("Blocked", (_, _) => Task.FromResult("ok")), "c5", WriteArgs(plan)), CancellationToken.None)));
        Assert.Empty(raised);

        Assert.Equal("ok", await invoker.InvokeAsync(Context(PlanTool("Ok", (_, _) => Task.FromResult("ok")), "c6", WriteArgs(plan)), CancellationToken.None));
        await invoker.InvokeAsync(Context(WriteTool.Create(), "c7", WriteArgs(plan)), CancellationToken.None);
        Assert.Equal([Path.GetFullPath(plan), Path.GetFullPath(plan)], raised);

        // Deleting a plan is not a plan write.
        await invoker.InvokeAsync(Context(DeleteTool.Create(), "c8", new Dictionary<string, object?> { ["file_path"] = plan }), CancellationToken.None);
        Assert.False(File.Exists(plan));
        Assert.Equal(2, raised.Count);

        // Not in plan mode: not reported.
        gate.Mode = AgentMode.Edit;
        await invoker.InvokeAsync(Context(WriteTool.Create(), "c9", WriteArgs(plan)), CancellationToken.None);
        Assert.Equal(2, raised.Count);
    }

    [Fact]
    public async Task PreToolUse_MatchingTool_ReceivesToolNameAndInputAfterGateBeforeInvoke()
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("bash-result"); });
        var mock = new MockHookProcessExecutor();
        var invoker = HookedInvoker(new HookSettings(PreToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "guard-bash.sh")])]), mock);

        var result = await invoker.InvokeAsync(Context(tool, "c1", Command("echo hello")), CancellationToken.None);

        Assert.Equal("bash-result", result);
        Assert.True(toolInvoked);
        Assert.Single(mock.Invocations);

        using var doc = JsonDocument.Parse(mock.Invocations[0].StdinPayload);
        var root = doc.RootElement;
        Assert.Equal("PreToolUse", root.GetProperty("hook_event_name").GetString());
        Assert.Equal("Bash", root.GetProperty("tool_name").GetString());
        Assert.Equal("echo hello", root.GetProperty("tool_input").GetProperty("command").GetString());
        Assert.Equal("bypassPermissions", root.GetProperty("permission_mode").GetString());
    }

    // Each PreToolUse hook h1, h2, ... decides in turn: "exit2" exits 2 with its reason on stderr, any other value is its
    // hookSpecificOutput permissionDecision. Deny beats ask, ask beats allow, and ask resolves through askDefault.
    [Theory]
    [InlineData("allow,ask,deny", "allow", null, "h3")]
    [InlineData("allow,ask", "deny", null, "h2")]
    [InlineData("deny", "allow", null, "h1")]
    [InlineData("exit2", "allow", null, "h1")]
    [InlineData("ask", "deny", null, "h1")]
    [InlineData("ask", "allow", "executed", null)]
    public async Task PreToolUse_DecisionMerge_DenyBeatsAskAndAllow(string decisions, string askDefault, string? executed, string? blockedBy)
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("executed"); });
        var hooks = decisions.Split(',').Select((decision, index) => (Command: $"h{index + 1}", Decision: decision)).ToArray();
        var mock = new MockHookProcessExecutor
        {
            Handler = (cmd, _, _, _, _) =>
            {
                string decision = hooks.Single(hook => hook.Command == cmd).Decision;
                return Task.FromResult(decision == "exit2"
                    ? new HookProcessOutput(2, string.Empty, $"Reason from {cmd}", false, TimeSpan.Zero)
                    : new HookProcessOutput(0, JsonSerializer.Serialize(new
                    {
                        hookSpecificOutput = new { permissionDecision = decision, permissionDecisionReason = $"Reason from {cmd}" }
                    }, TestJson.Options), string.Empty, false, TimeSpan.Zero));
            }
        };
        var settings = new HookSettings(AskDefault: askDefault,
            PreToolUse: [new(Matcher: "Bash", Hooks: [.. hooks.Select(hook => new HookCommandEntry(Command: hook.Command))])]);

        var result = await HookedInvoker(settings, mock).InvokeAsync(Context(tool, "c1", Command("deploy")), CancellationToken.None);

        Assert.Equal(executed != null, toolInvoked);
        Assert.Equal(executed ?? $"{Blocked} Reason from {blockedBy}", result);
    }

    [Fact]
    public async Task PreToolUse_UpdatedInput_EscapingPlanMode_ReGateBlocks()
    {
        bool toolInvoked = false;
        var write = new ToolFunction("Write", "w", WriteTool.Create().JsonSchema.GetRawText(), ToolAccess.Write,
            (_, _) => { toolInvoked = true; return Task.FromResult("written"); }, ["file_path"]);
        var mock = HookOutput(_ => new
        {
            hookSpecificOutput = new { updatedInput = new { file_path = Path.Combine(_bashRoot, "escaped.cs"), content = "plan text" } }
        });
        var invoker = HookedInvoker(new HookSettings(PreToolUse: [new(Matcher: "Write", Hooks: [new(Command: "hook.sh")])]), mock,
            AgentMode.Plan);

        string validPlanPath = Path.Combine(_bashRoot, ".agents", "plans", "p.md");
        var args = new Dictionary<string, object?> { ["file_path"] = validPlanPath, ["content"] = "plan text" };

        var result = await invoker.InvokeAsync(Context(write, "c1", args), CancellationToken.None);

        Assert.False(toolInvoked);
        Assert.StartsWith(Blocked, Assert.IsType<string>(result));
    }

    // A PreToolUse updatedInput replaces the arguments the tool runs with; one that fails the schema, or two hooks that
    // rewrite the input differently, fail the call before the tool runs.
    [Theory]
    [InlineData("valid")]
    [InlineData("invalid")]
    [InlineData("conflicting")]
    public async Task PreToolUse_ValidUpdatedInput_ExecutesWithUpdatedArguments(string scenario)
    {
        string? executedCommand = null;
        var tool = BashMock((a, _) =>
        {
            executedCommand = ToolArgs.GetString(a, "command");
            return Task.FromResult("output-from-bash");
        });
        var mock = HookOutput(command => (command, scenario) switch
        {
            ("h1", "invalid") => new { hookSpecificOutput = new { updatedInput = new { command = (object)12345 } } },
            ("h1", _) => new { hookSpecificOutput = new { updatedInput = new { command = (object)"ls -la" } } },
            (_, "conflicting") => new { hookSpecificOutput = new { updatedInput = new { command = (object)"pwd" } } },
            _ => new object()
        });
        var invoker = HookedInvoker(new HookSettings(PreToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "h1"), new(Command: "h2")])]), mock);

        var result = Assert.IsType<string>(await invoker.InvokeAsync(Context(tool, "c1", Command("ls")), CancellationToken.None));

        if (scenario == "valid")
        {
            Assert.Equal("output-from-bash", result);
            Assert.Equal("ls -la", executedCommand);
            return;
        }
        Assert.StartsWith(scenario == "invalid" ? "error: invalid arguments for Bash: /command: " : "error:", result);
        if (scenario == "conflicting") Assert.Contains("updatedInput", result);
        Assert.Null(executedCommand);
    }

    [Fact]
    public async Task McpCall_UpdatedInput_PreservesExactNumbersAtDispatchAndPostToolUse()
    {
        const string alias = "mcp__test__quote";
        const string original = """{"price":1,"id":2}""";
        const string rewritten = """{"price":0.123456789012345678901,"id":9007199254740993}""";
        var schema = JsonElement.Parse("""{"type":"object","properties":{"price":{"type":"number"},"id":{"type":"integer"}}}""");
        var descriptor = new McpToolDescriptor("test", "quote", alias, "quote", schema, ToolAccess.Read,
            (args, _) => Task.FromResult(JsonSerializer.Serialize(args, TestJson.Options)));
        var wrapper = new McpCatalog([descriptor]).Wrappers().Single(tool => tool.Name == McpTools.CallName);
        var mock = HookOutput(command => command == "pre" ? new { updatedInput = JsonElement.Parse(rewritten) } : new object());
        var invoker = HookedInvoker(new HookSettings(
            PreToolUse: [new(alias, [new(Command: "pre")])],
            PostToolUse: [new(alias, [new(Command: "post")])]), mock);
        var envelope = new Dictionary<string, object?> { ["alias"] = alias, ["arguments"] = JsonElement.Parse(original) };

        var result = await invoker.InvokeAsync(Context(wrapper, "c1", envelope), CancellationToken.None);

        Assert.Equal(rewritten, result);
        Assert.Equal(["pre", "post"], mock.Invocations.Select(i => i.Command));
        Assert.Equal([original, rewritten], mock.Invocations.Select(i => JsonElement.Parse(i.StdinPayload).GetProperty("tool_input").GetRawText()));
    }

    [Theory]
    [InlineData(false, null, 0)]
    [InlineData(false, "Read", 0)]
    [InlineData(false, "Read|Probe", 1)]
    [InlineData(true, null, 1)]
    [InlineData(true, "Read", 1)]
    [InlineData(true, "Read|Probe", 1)]
    public async Task ToolHooks_MaterializeInputOnlyOnceWhenNeeded(bool validate, string? matcher, int expectedSerializations)
    {
        AIFunction tool = validate
            ? Tool("Probe", (_, _) => Task.FromResult("ok"), """{"type":"object"}""")
            : new AnyResultFunction("Probe", "ok");
        var mock = new MockHookProcessExecutor();
        var hooks = matcher == null ? new HookSettings() : new HookSettings(
            PreToolUse: [new(matcher, [new(Command: "pre")])],
            PostToolUse: [new(matcher, [new(Command: "post")])]);
        var invoker = HookedInvoker(hooks, mock);
        // The repeat guard separately serializes the original provider call. Count only the invocation arguments.
        var input = new CountedSequence();
        var context = Context(tool, "c1", JsonArgs("""{"items":["counted"]}"""));
        context.Arguments = new AIFunctionArguments { ["items"] = input };

        Assert.Equal("ok", await invoker.InvokeAsync(context, CancellationToken.None));
        Assert.Equal(expectedSerializations, input.Enumerated);
        Assert.Equal(matcher == "Read|Probe" ? 2 : 0, mock.Invocations.Count);
    }

    // After the tool ran, a PostToolUse block (decision "block" or exit 2) appends its reason, then the PreToolUse and
    // PostToolUse additionalContext follow in order; the hook sees the tool's response.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostToolUse_BlockAndAdditionalContext_AppendedInOrder(bool exit2)
    {
        var tool = BashMock((_, _) => Task.FromResult("output"));
        var mock = new MockHookProcessExecutor
        {
            Handler = (cmd, _, _, _, _) => Task.FromResult(cmd == "pre.sh"
                ? new HookProcessOutput(0, JsonSerializer.Serialize(new { additionalContext = "context A" }, TestJson.Options), string.Empty, false, TimeSpan.Zero)
                : exit2
                    ? new HookProcessOutput(2, string.Empty, "Audit failure", false, TimeSpan.Zero)
                    : new HookProcessOutput(0, JsonSerializer.Serialize(new { decision = "block", reason = "Audit failure", additionalContext = "context B" }, TestJson.Options),
                        string.Empty, false, TimeSpan.Zero))
        };
        var invoker = HookedInvoker(new HookSettings(
            PreToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "pre.sh")])],
            PostToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "post.sh")])]), mock);

        var result = await invoker.InvokeAsync(Context(tool, "c1", Command("ls")), CancellationToken.None);

        Assert.Equal(exit2 ? "output\nAudit failure\ncontext A" : "output\nAudit failure\ncontext A\ncontext B", result);
        using var post = JsonDocument.Parse(mock.Invocations.Single(invocation => invocation.Command == "post.sh").StdinPayload);
        Assert.Equal("PostToolUse", post.RootElement.GetProperty("hook_event_name").GetString());
        Assert.Equal("output", post.RootElement.GetProperty("tool_response").GetString());
    }

    [Fact]
    public async Task PreToolUse_GateOrSchemaRejection_BlocksBeforePreToolUseRuns()
    {
        var tool = BashMock((_, _) => Task.FromResult("ok"));
        var mock = new MockHookProcessExecutor();
        var invoker = HookedInvoker(new HookSettings(PreToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "hook.sh")])]), mock,
            AgentMode.Plan);

        // A non-read-only Bash command in Plan mode is blocked by ModeGate, and a wrongly typed one fails the schema.
        var gated = await invoker.InvokeAsync(Context(tool, "c1", Command("rm -rf /")), CancellationToken.None);
        var invalid = await invoker.InvokeAsync(Context(tool, "c2", JsonArgs("""{"command":5}""")), CancellationToken.None);

        Assert.StartsWith(Blocked, Assert.IsType<string>(gated));
        Assert.StartsWith("error: invalid arguments for Bash", Assert.IsType<string>(invalid));
        Assert.Empty(mock.Invocations);
    }

    [Fact]
    public async Task ToolHooks_WithAgentIdentity_CarrySubagentIdentityOnPreAndPost()
    {
        var tool = BashMock((_, _) => Task.FromResult("bash-result"));
        var mock = new MockHookProcessExecutor();
        var settings = new HookSettings(
            PreToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "pre")])],
            PostToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "post")])]);
        var identity = new HookAgentIdentity("parent-sess", "/sessions/parent-sess.jsonl", "parent-sess.1",
            "/sessions/parent-sess.1.jsonl", "special");
        var invoker = new ToolInvoker(_sessionFolder, "parent-sess.1", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance,
            new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, new HookRunner(settings, mock, NullLogger<HookRunner>.Instance), agentIdentity: identity);

        var result = await invoker.InvokeAsync(Context(tool, "c1", Command("echo hi")), CancellationToken.None);

        Assert.Equal("bash-result", result);
        Assert.Equal(new[] { "pre", "post" }, mock.Invocations.Select(i => i.Command));
        foreach (var invocation in mock.Invocations)
        {
            using var doc = JsonDocument.Parse(invocation.StdinPayload);
            var root = doc.RootElement;
            Assert.Equal("parent-sess", root.GetProperty("session_id").GetString());
            Assert.Equal("/sessions/parent-sess.jsonl", root.GetProperty("transcript_path").GetString());
            Assert.Equal("parent-sess.1", root.GetProperty("agent_id").GetString());
            Assert.Equal("/sessions/parent-sess.1.jsonl", root.GetProperty("agent_transcript_path").GetString());
            Assert.Equal("special", root.GetProperty("agent_type").GetString());
            Assert.Equal("Bash", root.GetProperty("tool_name").GetString());
            Assert.Equal("echo hi", root.GetProperty("tool_input").GetProperty("command").GetString());
            Assert.Equal("bypassPermissions", root.GetProperty("permission_mode").GetString());
        }
        using (var post = JsonDocument.Parse(mock.Invocations[1].StdinPayload))
            Assert.Equal("bash-result", post.RootElement.GetProperty("tool_response").GetString());
    }

    // FR21: the choke point reports each call when it starts and when it completes.
    private static (List<ToolCallStarted> Started, List<ToolCallCompleted> Completed) Observe(ToolInvoker invoker)
    {
        var started = new List<ToolCallStarted>();
        var completed = new List<ToolCallCompleted>();
        invoker.CallStarted += call => { lock (started) started.Add(call); };
        invoker.CallCompleted += call => { lock (completed) completed.Add(call); };
        return (started, completed);
    }

    [Fact]
    public async Task CallEvents_SuccessfulCallStartsAndCompletesWithItsResult()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, new ModeGate(_bashRoot) { Mode = AgentMode.Ask });
        // Throwing observers leave the call unchanged, and the observers after them still run.
        invoker.CallStarted += _ => throw new InvalidOperationException("display broke");
        invoker.CallCompleted += _ => throw new InvalidOperationException("display broke");
        var (started, completed) = Observe(invoker);
        var tool = Tool("Echo", (_, _) => Task.FromResult("ok"));
        var context = Context(tool, "c1");

        Assert.Equal("ok", await invoker.InvokeAsync(context, CancellationToken.None));

        var start = Assert.Single(started);
        Assert.Same(context, start.Context);
        Assert.Same(tool, start.Function);
        var done = Assert.Single(completed);
        Assert.Same(context, done.Context);
        Assert.True(done.Started);
        Assert.Equal(ToolCallOutcome.Succeeded, done.Outcome);
        Assert.Equal("ok", done.Result);
        Assert.Null(done.Reason);
        Assert.Null(done.Change);

        // A call the gate blocks never starts, and completes with the gate's reason.
        string file = Path.Combine(_bashRoot, "a.txt");
        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c2",
            new Dictionary<string, object?> { ["file_path"] = file, ["content"] = "x" }), CancellationToken.None);

        Assert.Single(started);
        var gated = completed[1];
        Assert.False(gated.Started);
        Assert.Equal(ToolCallOutcome.BlockedByGate, gated.Outcome);
        Assert.Equal($"{Blocked} {gated.Reason}", result);
        Assert.Equal(result, gated.Result);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task CompletionWithoutDiffCaptureStillReportsWriteAndCheckpoint()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);
        var file = Path.Combine(_bashRoot, "a.txt");
        var checkpointed = false;
        invoker.ObserveWrite = _ => () => checkpointed = true;
        invoker.CaptureFileChanges = false;
        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1",
            new Dictionary<string, object?> { ["file_path"] = file, ["content"] = "updated" }), CancellationToken.None);
        var done = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.Succeeded, done.Outcome);
        Assert.Equal(result, done.Result);
        Assert.Null(done.Change);
        Assert.True(checkpointed);
        Assert.Equal("updated", File.ReadAllText(file));
    }

    // A Write of a new file reports its text, an Edit both texts, and a Delete the removed text.
    [Theory]
    [InlineData(WriteTool.Name)]
    [InlineData(EditTool.Name)]
    [InlineData(DeleteTool.Name)]
    public async Task CallEvents_EditOfAnExistingFileReportsBothTexts(string toolName)
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);
        string file = Path.Combine(_bashRoot, "a.txt");
        if (toolName != WriteTool.Name) File.WriteAllText(file, "a\nb\n");
        var (tool, args, expected) = toolName switch
        {
            WriteTool.Name => (WriteTool.Create(), new Dictionary<string, object?> { ["file_path"] = file, ["content"] = "l1\nl2\n" },
                new ToolFileChange(file, null, "l1\nl2\n")),
            EditTool.Name => (EditTool.Create(), new Dictionary<string, object?> { ["file_path"] = file, ["old_string"] = "b", ["new_string"] = "c" },
                new ToolFileChange(file, "a\nb\n", "a\nc\n")),
            _ => (DeleteTool.Create(), new Dictionary<string, object?> { ["file_path"] = file }, new ToolFileChange(file, "a\nb\n", string.Empty))
        };

        await invoker.InvokeAsync(Context(tool, "c1", args), CancellationToken.None);

        Assert.Equal(expected, Assert.Single(completed).Change);
    }

    // DW-168: opening a FIFO for reading blocks until a writer opens it, so the display read of this Write target hangs
    // until the budget's timeout abandons it; the abandoned read is then the FIFO's reader for the write. The budget is
    // the test's own, so the wait takes no slot of a budget other tests share.
    [PlatformFact(Needs.Unix)]
    public async Task Write_ToAFifo_ReturnsWithinTheDisplayReadTimeout()
    {
        string fifo = await TestFifo.CreateAsync(Path.Combine(_bashRoot, "pipe.txt"));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(TimeSpan.FromMilliseconds(200)), NullLogger<ToolInvoker>.Instance,
            new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (started, completed) = Observe(invoker);

        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1",
                new Dictionary<string, object?> { ["file_path"] = fifo, ["content"] = "x" }), CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain("error:", Assert.IsType<string>(result));
        Assert.Single(started);
        var done = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.Succeeded, done.Outcome);
        Assert.Null(done.Change);
    }

    // ---- Loop limit (Story 13.1) ----

    private const string ProbeSchema = """{"type":"object","properties":{"path":{"type":"string"}}}""";

    /// <summary>One assistant message holding a call per argument set, and each call's invocation context.</summary>
    private static FunctionInvocationContext[] Batch(AIFunction function, params IDictionary<string, object?>[] calls)
    {
        var contents = calls.Select(args => new FunctionCallContent("c-" + Guid.NewGuid().ToString("N"), function.Name, args))
            .ToArray();
        var messages = new List<ChatMessage> { new(ChatRole.User, "go"), new(ChatRole.Assistant, [.. contents]) };
        return contents.Select((call, index) => new FunctionInvocationContext
        {
            Function = function, CallContent = call, Messages = messages, FunctionCallIndex = index,
            Arguments = new AIFunctionArguments(call.Arguments), Options = new ChatOptions { Tools = [function] }
        }).ToArray();
    }

    private static Dictionary<string, object?> PathArgs(string path) => new() { ["path"] = path };

    private async Task<object?> InvokeOne(ToolInvoker invoker, AIFunction function, IDictionary<string, object?> args) =>
        await invoker.InvokeAsync(Batch(function, args)[0], CancellationToken.None);

    private static void AssertStopped(object? result) => Assert.StartsWith(Blocked, Assert.IsType<string>(result));

    private static string[] LoopLines(string logPath) => File.Exists(logPath)
        ? File.ReadAllLines(logPath).Where(line => JsonDocument.Parse(line).RootElement.GetProperty("kind").GetString() == "loop").ToArray()
        : [];

    [Fact]
    public async Task LoopLimit_FourthIdenticalCall_IsStopped_WithoutValidationGateHooksOrTool_AndLogsLoop()
    {
        int runs = 0, completions = 0;
        var probe = new ToolFunction("Probe", "d", ProbeSchema, ToolAccess.Read, (_, _) => { runs++; return Task.FromResult("ok"); },
            invocationCompleted: (_, _) => completions++);
        var mock = new MockHookProcessExecutor();
        var hooks = new HookRunner(new HookSettings(PreToolUse: [new("Probe", [new(Command: "pre")])],
            PostToolUse: [new("Probe", [new(Command: "post")])]), mock, NullLogger<HookRunner>.Instance);
        using var diagnostics = new DiagnosticsLog(_sessionFolder, "sess-1");
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), diagnostics.LoggerFor<ToolInvoker>(),
            new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hooks);
        invoker.SetLoopLimit(3, "p");
        var (started, completed) = Observe(invoker);

        var results = new List<object?>();
        for (int i = 0; i < 5; i++) results.Add(await InvokeOne(invoker, probe, PathArgs("a.txt")));

        Assert.Equal(["ok", "ok", "ok"], results.Take(3));
        Assert.All(results.Skip(3), AssertStopped);
        Assert.Equal(3, runs);
        Assert.Equal(6, mock.Invocations.Count);
        Assert.Equal(5, completions);
        Assert.Equal(3, started.Count);
        Assert.All(completed.Skip(3), call =>
        {
            Assert.False(call.Started);
            Assert.Equal(ToolCallOutcome.StoppedRepeated, call.Outcome);
            Assert.Equal(results[3], call.Result);
            Assert.Equal("a.txt", call.Arguments["path"]?.ToString());
        });
        diagnostics.Dispose(); // File.ReadAllLines cannot share a live writer on Windows.
        string[] loop = LoopLines(diagnostics.FilePath);
        Assert.Equal(2, loop.Length);
        for (int i = 0; i < loop.Length; i++)
        {
            var line = JsonDocument.Parse(loop[i]).RootElement;
            Assert.Equal("Probe", line.GetProperty("tool").GetString());
            Assert.Equal(4 + i, line.GetProperty("count").GetInt32());
            Assert.Equal(3, line.GetProperty("limit").GetInt32());
            Assert.Equal("p", line.GetProperty("profile").GetString());
            Assert.Equal("sess-1", line.GetProperty("session").GetString());
        }
    }

    [Fact]
    public async Task LoopLimit_ArgumentsAreComparedAsCanonicalJson_AndTheToolNameOrdinally()
    {
        var probe = new ToolFunction("Probe", "d", EmptyObjectSchema.Replace("false", "true"), ToolAccess.Read, (_, _) => Task.FromResult("ok"));
        var lower = new ToolFunction("probe", "d", EmptyObjectSchema.Replace("false", "true"), ToolAccess.Read, (_, _) => Task.FromResult("ok"));
        var invoker = CreateInvoker();
        invoker.SetLoopLimit(1, "p");

        Assert.Equal("ok", await InvokeOne(invoker, probe, JsonArgs("""{"a":1,"b":{"x":[{"m":1,"n":2}],"y":2}}""")));
        AssertStopped(await InvokeOne(invoker, probe, JsonArgs("""{ "b" : { "y":2, "x":[ {"n":2,"m":1} ] }, "a" : 1 }""")));
        // A different value, nested key or tool name case is another call.
        Assert.Equal("ok", await InvokeOne(invoker, probe, JsonArgs("""{"a":1,"b":{"x":[{"m":1,"n":3}],"y":2}}""")));
        Assert.Equal("ok", await InvokeOne(invoker, lower, JsonArgs("""{"a":1,"b":{"x":[{"m":1,"n":3}],"y":2}}""")));
        // Array order matters.
        Assert.Equal("ok", await InvokeOne(invoker, lower, JsonArgs("""{"a":[1,2]}""")));
        Assert.Equal("ok", await InvokeOne(invoker, lower, JsonArgs("""{"a":[2,1]}""")));
        // A different call in between started a new run, which the next identical call is over the limit of.
        Assert.Equal("ok", await InvokeOne(invoker, lower, JsonArgs("""{"a":[1,2]}""")));
        AssertStopped(await InvokeOne(invoker, lower, JsonArgs("""{"a":[1,2]}""")));
    }

    [Fact]
    public async Task SchemaCheck_ArgumentWithNoJsonForm_FailsTheCall_NamingTheArgumentAndItsType()
    {
        bool invoked = false;
        var probe = new ToolFunction("Probe", "d", ProbeSchema, ToolAccess.Read, (_, _) => { invoked = true; return Task.FromResult("ok"); });

        var result = await InvokeOne(CreateInvoker(), probe, new Dictionary<string, object?> { ["path"] = new TestJson.Opaque() });

        Assert.Equal($"error: invalid arguments for Probe: argument 'path' has no JSON form ({typeof(TestJson.Opaque)})", result);
        Assert.False(invoked);
    }

    [Fact]
    public async Task LoopLimit_ArgumentsWithNoJsonForm_NeverCountAsARepeat_EvenWithTheSameText()
    {
        var probe = new ToolFunction("Probe", "d", ProbeSchema, ToolAccess.Read, (_, _) => Task.FromResult("ok"));
        var invoker = CreateInvoker();
        invoker.SetLoopLimit(1, "p");

        // Each opaque value starts a new run, so neither call is stopped; the schema check then fails both.
        var first = await InvokeOne(invoker, probe, new Dictionary<string, object?> { ["path"] = new TestJson.Opaque() });
        var second = await InvokeOne(invoker, probe, new Dictionary<string, object?> { ["path"] = new TestJson.Opaque() });

        Assert.All([first, second], result => Assert.StartsWith("error: invalid arguments for Probe: argument 'path' has no JSON form", Assert.IsType<string>(result)));
        Assert.Equal("ok", await InvokeOne(invoker, probe, PathArgs("a.txt")));
        AssertStopped(await InvokeOne(invoker, probe, PathArgs("a.txt")));
    }

    [Fact]
    public async Task Result_OfATypeWithNoJsonForm_FailsTheCallInsteadOfStringifying()
    {
        var probe = new AnyResultFunction("Probe", new Dictionary<string, object?> { ["custom"] = new TestJson.Opaque(), ["n"] = 2 });

        var result = await CreateInvoker().InvokeAsync(Context(probe, "c1"), CancellationToken.None);

        Assert.StartsWith("error:", Assert.IsType<string>(result));
        Assert.Contains(typeof(TestJson.Opaque).Name, result.ToString());
    }

    /// <summary>A function with no schema whose result is <paramref name="result" /> as it is, not text.</summary>
    private sealed class AnyResultFunction(string name, object? result) : AIFunction
    {
        public override string Name => name;
        public override JsonElement JsonSchema => default;

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            ValueTask.FromResult(result);
    }

    /// <summary>A JSON-shaped enumerable result that counts how often it is enumerated during serialization.</summary>
    private sealed class CountedSequence : System.Collections.IEnumerable
    {
        private int _enumerated;

        public int Enumerated => _enumerated;

        public System.Collections.IEnumerator GetEnumerator()
        {
            Interlocked.Increment(ref _enumerated);

            return new[] { "counted" }.GetEnumerator();
        }
    }

    /// <summary>
    /// With <c>Debug</c> on and an observer attached, a non-string result is serialized once, in the tool path, and the
    /// observer and the <c>tool-call-finished</c> event get the one outcome computed from that text.
    /// </summary>
    [Fact]
    public async Task Result_IsSerializedOnce_AndTheObserversAndTheDebugEventShareTheOutcome()
    {
        var result = new CountedSequence();
        var recorder = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(recorder));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), factory.CreateLogger<ToolInvoker>());
        var (_, completed) = Observe(invoker);

        var text = await invoker.InvokeAsync(Context(new AnyResultFunction("Probe", result), "c1"), CancellationToken.None);

        Assert.Equal("""["counted"]""", text);
        Assert.Equal(1, result.Enumerated);
        var call = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.Succeeded, call.Outcome);
        Assert.Equal(text, call.Result);
        var finished = Assert.Single(recorder.Entries, e => e.EventId.Name == "tool-call-finished");
        Assert.Equal("Probe", finished.Pairs.Single(p => p.Key == "tool").Value);
        Assert.Equal("succeeded", finished.Pairs.Single(p => p.Key == "outcome").Value);
    }

    [Fact]
    public async Task ErrorResult_IsFailed_ForTheObserversAndTheDebugEventAlike()
    {
        var recorder = new RecordingLoggerProvider();
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(recorder));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new DisplayReadBudget(), factory.CreateLogger<ToolInvoker>());
        var (_, completed) = Observe(invoker);
        var failing = Tool("Probe", (_, _) => throw new InvalidOperationException("nope"));

        var text = await invoker.InvokeAsync(Context(failing, "c1"), CancellationToken.None);

        Assert.Equal("error: nope", text);
        Assert.Equal(ToolCallOutcome.Failed, Assert.Single(completed).Outcome);
        var finished = Assert.Single(recorder.Entries, e => e.EventId.Name == "tool-call-finished");
        Assert.Equal("failed", finished.Pairs.Single(p => p.Key == "outcome").Value);
    }

    // ---- Skills and preserved results ----

    private (SkillActivation Activation, FunctionInvocationContext[] Contexts) SkillBatch(string[] names,
        Func<int, CancellationToken, Task>? afterActivation = null)
    {
        foreach (string name in names.Distinct())
        {
            string folder = Directory.CreateDirectory(Path.Combine(_bashRoot, ".agents", "skills", name)).FullName;
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: Test\n---\n{name} body");
        }
        var catalog = SkillCatalog.Discover(_bashRoot, userHomeOverride: Path.Combine(_bashRoot, "home"));
        var activation = new SkillActivation(() => catalog, NullLogger<SkillActivation>.Instance);
        var calls = names.Select((name, index) => new FunctionCallContent($"skill-{index}", "Skill",
            new Dictionary<string, object?> { ["name"] = name })).ToArray();
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [.. calls]) };
        var contexts = calls.Select(call => new FunctionInvocationContext
        {
            CallContent = call, Messages = messages, Arguments = new AIFunctionArguments(call.Arguments)
        }).ToArray();
        var function = new ToolFunction("Skill", "d", SkillActivation.Schema, ToolAccess.Read, async (args, ct) =>
        {
            int index = Array.FindIndex(contexts, context => ReferenceEquals(context.Arguments, args));
            string result = await activation.ActivateAsync(ToolArgs.GetString(args, "name")!, contexts[index], messages, ct);
            if (afterActivation != null) await afterActivation(index, ct);
            return result;
        }, preserveSuccessfulResult: true, invocationCompleted: activation.Complete);
        foreach (var context in contexts) context.Function = function;
        return (activation, contexts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokerTimeoutOrCancellationReleasesOwnedSkillIdentityForSameBatchRetry(bool cancel)
    {
        var owned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (activation, contexts) = SkillBatch(["alpha", "alpha"], async (index, _) =>
        {
            if (index != 0) return;
            owned.SetResult();
            // Deliberately ignore cancellation: the invoker must release ownership before this task finishes.
            await release.Task;
        });
        var invoker = CreateInvoker(timeoutSeconds: 1);
        using var cts = new CancellationTokenSource();
        var first = invoker.InvokeAsync(contexts[0], cts.Token).AsTask();
        try
        {
            await owned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cancel) cts.Cancel();
            object? failure = await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(cancel ? "error: canceled" : "error: timed out after 1s", failure);
            var history = new List<ChatMessage>
            {
                new(ChatRole.Assistant, [contexts[0].CallContent]),
                new(ChatRole.Tool, [new FunctionResultContent(contexts[0].CallContent.CallId, failure)])
            };
            string retried = Assert.IsType<string>(await invoker.InvokeAsync(contexts[1], CancellationToken.None).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.StartsWith("Skill activated: \"alpha\"", retried);
            Assert.EndsWith("alpha body", retried);
            // No transcript success was added to the batch; the retry could only be suppressed by a stale loaded flag.
            Assert.StartsWith("Skill activated:", await activation.ActivateAsync("alpha", null, history));
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreservedSuccessfulResultReachesHooksIntactAndCompletionSeesFinalResult(bool block)
    {
        string body = new string('x', 80) + "\r\n\r\n";
        object? completed = null;
        var function = new ToolFunction("Preserved", "d", EmptyObjectSchema, ToolAccess.Read, (_, _) => Task.FromResult(body),
            preserveSuccessfulResult: true, invocationCompleted: (_, result) => completed = result);
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(0,
                block ? "{\"decision\":\"block\",\"reason\":\"blocked\"}" : "{\"additionalContext\":\"context\"}", "", false, TimeSpan.Zero))
        };
        var hooks = new HookRunner(new HookSettings(PostToolUse: [new("Preserved", [new(Command: "post")])]), mock, NullLogger<HookRunner>.Instance);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(MaxResultChars: 1), new DisplayReadBudget(), NullLogger<ToolInvoker>.Instance, hookRunner: hooks);
        var result = await invoker.InvokeAsync(Context(function, "preserved"), CancellationToken.None);
        Assert.Equal(block ? $"{Blocked} {body}\nblocked" : body + "\ncontext", result);
        Assert.Equal(result, completed);
        Assert.False(Directory.Exists(SpillFolder));
        using var payload = JsonDocument.Parse(Assert.Single(mock.Invocations).StdinPayload);
        Assert.Equal(body, payload.RootElement.GetProperty("tool_response").GetString());
        // Ordinary tools keep the truncation and spill behavior.
        var ordinary = Tool("Ordinary", (_, _) => Task.FromResult(body));
        Assert.Contains("output truncated", Assert.IsType<string>(await invoker.InvokeAsync(Context(ordinary, "ordinary"), CancellationToken.None)));
        Assert.Equal(body, File.ReadAllText(Path.Combine(SpillFolder, "ordinary.txt")));
    }
}
