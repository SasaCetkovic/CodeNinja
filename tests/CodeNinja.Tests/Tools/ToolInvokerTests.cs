using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Hooks;
using CodeNinja.Session;
using CodeNinja.Skills;
using CodeNinja.Tests.Contracts;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Tools;

public sealed class ToolInvokerTests : IDisposable
{
    private const string EmptyObjectSchema = """{"type":"object","properties":{},"additionalProperties":false}""";

    private readonly string _sessionFolder = Path.Combine(Path.GetTempPath(), "cn-invoker-" + Guid.NewGuid().ToString("N"));

    private readonly string _bashRoot = Directory.CreateTempSubdirectory("cn-invoker-bash-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_sessionFolder)) Directory.Delete(_sessionFolder, recursive: true);
        if (Directory.Exists(_bashRoot)) Directory.Delete(_bashRoot, recursive: true);
    }

    private ToolInvoker CreateInvoker(int maxResultChars = 10000, int timeoutSeconds = 120) =>
        new(_sessionFolder, "sess-1", new ToolSettings(MaxResultChars: maxResultChars, TimeoutSeconds: timeoutSeconds));

    [Fact]
    public async Task ThrowingCompletionCallbackReturnsAnOrdinaryErrorResult()
    {
        var function = new ToolFunction("Observed", "d", EmptyObjectSchema, "read", (_, _) => Task.FromResult("ok"),
            invocationCompleted: (_, _) => throw new InvalidOperationException("completion\nfailed"));
        Assert.Equal("error: completion failed", await CreateInvoker().InvokeAsync(Context(function, "observed"), CancellationToken.None));
    }

    private (SkillActivation Activation, FunctionInvocationContext[] Contexts) SkillBatch(string[] names,
        Func<int, CancellationToken, Task>? afterActivation = null)
    {
        foreach (string name in names.Distinct())
        {
            string folder = Directory.CreateDirectory(Path.Combine(_bashRoot, ".agents", "skills", name)).FullName;
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: Test\n---\n{name} body");
        }
        var catalog = SkillCatalog.Discover(_bashRoot, userHomeOverride: Path.Combine(_bashRoot, "home"));
        var activation = new SkillActivation(() => catalog);
        var calls = names.Select((name, index) => new FunctionCallContent($"skill-{index}", "Skill",
            new Dictionary<string, object?> { ["name"] = name })).ToArray();
        var messages = new List<ChatMessage> { new(ChatRole.Assistant, [.. calls]) };
        var contexts = calls.Select(call => new FunctionInvocationContext
        {
            CallContent = call, Messages = messages, Arguments = new AIFunctionArguments(call.Arguments)
        }).ToArray();
        var function = new ToolFunction("Skill", "d", SkillActivation.Schema, "read", async (args, ct) =>
        {
            int index = Array.FindIndex(contexts, context => ReferenceEquals(context.Arguments, args));
            string result = await activation.ActivateAsync(ToolArgs.GetString(args, "name")!, contexts[index], messages, ct);
            if (afterActivation != null) await afterActivation(index, ct);
            return result;
        }, preserveSuccessfulResult: true, invocationCompleted: activation.Complete);
        foreach (var context in contexts) context.Function = function;
        return (activation, contexts);
    }

    [Fact]
    public async Task DifferentSkillIdentitiesRunWhileAnotherSkillsPostHookIsSlow()
    {
        var alphaInHook = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAlpha = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mock = new MockHookProcessExecutor
        {
            Handler = async (_, _, payload, _, ct) =>
            {
                using var json = JsonDocument.Parse(payload);
                if (json.RootElement.GetProperty("tool_input").GetProperty("name").GetString() == "alpha")
                {
                    alphaInHook.SetResult();
                    await releaseAlpha.Task.WaitAsync(ct);
                }
                return new HookProcessOutput(0, "{}", "", false, TimeSpan.Zero);
            }
        };
        var hooks = new HookRunner(new HookSettings(PostToolUse: [new("Skill", [new(Command: "slow")])]), mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(TimeoutSeconds: 1), hookRunner: hooks);
        var (_, contexts) = SkillBatch(["alpha", "beta"]);
        var alpha = invoker.InvokeAsync(contexts[0], CancellationToken.None).AsTask();
        try
        {
            await alphaInHook.Task.WaitAsync(TimeSpan.FromSeconds(5));
            string beta = Assert.IsType<string>(await invoker.InvokeAsync(contexts[1], CancellationToken.None).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.StartsWith("Skill activated: \"beta\"", beta);
            Assert.False(alpha.IsCompleted);
        }
        finally { releaseAlpha.TrySetResult(); }
        Assert.StartsWith("Skill activated: \"alpha\"", Assert.IsType<string>(await alpha.WaitAsync(TimeSpan.FromSeconds(5))));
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
            Assert.Equal(cancel ? "error: cancelled" : "error: timed out after 1s", failure);
            var history = new List<ChatMessage>
            {
                new(ChatRole.Assistant, [contexts[0].CallContent]),
                new(ChatRole.Tool, [new FunctionResultContent(contexts[0].CallContent.CallId, failure)])
            };
            Assert.Empty(SkillActivation.LoadedIdentities(history));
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
        var function = new ToolFunction("Preserved", "d", EmptyObjectSchema, "read", (_, _) => Task.FromResult(body),
            preserveSuccessfulResult: true, invocationCompleted: (_, result) => completed = result);
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(0,
                block ? "{\"decision\":\"block\",\"reason\":\"blocked\"}" : "{\"additionalContext\":\"context\"}", "", false, TimeSpan.Zero))
        };
        var hooks = new HookRunner(new HookSettings(PostToolUse: [new("Preserved", [new(Command: "post")])]), mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(MaxResultChars: 1), hookRunner: hooks);
        var result = await invoker.InvokeAsync(Context(function, "preserved"), CancellationToken.None);
        Assert.Equal(block ? "tool call blocked: " + body + "\nblocked" : body + "\ncontext", result);
        Assert.Equal(result, completed);
        Assert.False(Directory.Exists(invoker.SpillFolder));
        using var payload = JsonDocument.Parse(Assert.Single(mock.Invocations).StdinPayload);
        Assert.Equal(body, payload.RootElement.GetProperty("tool_response").GetString());
        // Ordinary tools keep the truncation and spill behavior.
        var ordinary = Tool("Ordinary", (_, _) => Task.FromResult(body));
        Assert.Contains("output truncated", Assert.IsType<string>(await invoker.InvokeAsync(Context(ordinary, "ordinary"), CancellationToken.None)));
        Assert.Equal(body, File.ReadAllText(Path.Combine(invoker.SpillFolder, "ordinary.txt")));
    }

    [Fact]
    public async Task PreservationDoesNotExemptErrorsAndCompletionRunsForSchemaFailures()
    {
        object? completed = null;
        var function = new ToolFunction("Preserved", "d", EmptyObjectSchema, "read", (_, _) => Task.FromResult("error: " + new string('x', 100)),
            preserveSuccessfulResult: true, invocationCompleted: (_, result) => completed = result);
        var invoker = CreateInvoker(maxResultChars: 10);
        Assert.Contains("output truncated", Assert.IsType<string>(await invoker.InvokeAsync(Context(function, "error"), CancellationToken.None)));
        var result = await invoker.InvokeAsync(Context(function, "invalid", new Dictionary<string, object?> { ["extra"] = true }), CancellationToken.None);
        Assert.StartsWith("error: invalid arguments", Assert.IsType<string>(result));
        Assert.Equal(result, completed);
    }

    private static FunctionInvocationContext Context(AIFunction function, string callId, IDictionary<string, object?>? args = null) =>
        new()
        {
            Function = function,
            Arguments = new AIFunctionArguments(args ?? new Dictionary<string, object?>()),
            CallContent = new FunctionCallContent(callId, function.Name, args)
        };

    private static FunctionInvocationContext BashContext(AIFunction function, string callId, IDictionary<string, object?> args) =>
        Context(function, callId, args);

    [Fact]
    public async Task ManagedToolCancellationWaitsForCleanupBeforeReturning()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cleanedUp = false;
        var managed = new ToolFunction("Managed", "d", EmptyObjectSchema, "read", async (_, token) =>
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
        Assert.Equal("error: cancelled", await call.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(cleanedUp);
    }

    [Fact]
    public async Task Invoker_BashTimeoutLongerThanGenericTimeout_IsNotPreempted()
    {
        var args = new Dictionary<string, object?> { ["command"] = "sleep 1.5; echo done", ["timeout"] = 10000 };

        var result = await CreateInvoker(timeoutSeconds: 1).InvokeAsync(BashContext(new BashTool(_bashRoot, null).Create(), "c1", args), CancellationToken.None);

        Assert.Equal("done\nexit code: 0", result);
    }

    [Fact]
    public async Task Invoker_LargeOutput_TruncatedAndSpilled()
    {
        var args = new Dictionary<string, object?> { ["command"] = "head -c 500 /dev/zero | tr '\\0' a" };

        var result = Assert.IsType<string>(await CreateInvoker(maxResultChars: 40)
            .InvokeAsync(BashContext(new BashTool(_bashRoot, null).Create(), "call_big", args), CancellationToken.None));

        string spillPath = Path.Combine(_sessionFolder, "sess-1.spill", "call_big.txt");
        Assert.Equal(new string('a', 40) + $"\n[output truncated: showing 40 of 513 characters; full output saved to {spillPath}]", result);
        Assert.Equal(new string('a', 500) + "\nexit code: 0", File.ReadAllText(spillPath));
    }

    [Fact]
    public async Task Invoker_Cancelled_ReturnsCancelledError_AndTreeIsKilled()
    {
        using var cts = new CancellationTokenSource();
        var args = new Dictionary<string, object?> { ["command"] = "sleep 30 & echo $! > pid; wait" };
        var call = CreateInvoker().InvokeAsync(BashContext(new BashTool(_bashRoot, null).Create(), "c1", args), cts.Token).AsTask();
        int pid = await BashToolTests.ReadPidAsync(_bashRoot, "pid");

        cts.Cancel();

        Assert.Equal("error: cancelled", await call);
        await BashToolTests.AssertGoneAsync(pid);
    }

    private static ToolFunction Tool(string name, Func<AIFunctionArguments, CancellationToken, Task<string>> handler, string schema = EmptyObjectSchema) =>
        new(name, name + " tool", schema, "read", handler);

    [Fact]
    public async Task SchemaFailure_MissingRequired_ReturnsErrorAndDoesNotInvoke()
    {
        bool invoked = false;
        var read = new ToolFunction("Read", "d", """{"type":"object","properties":{"file_path":{"type":"string"}},"required":["file_path"]}""", "read",
            (_, _) => { invoked = true; return Task.FromResult("x"); });

        var result = await CreateInvoker().InvokeAsync(Context(read, "c1"), CancellationToken.None);

        string text = Assert.IsType<string>(result);
        Assert.StartsWith("error: invalid arguments for Read: ", text);
        Assert.Contains("file_path", text);
        Assert.DoesNotContain("\n", text);
        Assert.False(invoked);
    }

    [Fact]
    public async Task SchemaCache_IsPerFunction_SoSameNamedToolsKeepTheirOwnSchemas()
    {
        var strict = Tool("Same", (_, _) => Task.FromResult("strict ran"),
            """{"type":"object","properties":{"n":{"type":"integer"}},"required":["n"]}""");
        var loose = Tool("Same", (_, _) => Task.FromResult("loose ran"), """{"type":"object"}""");
        var first = CreateInvoker();
        var second = CreateInvoker();

        foreach (var invoker in new[] { first, second, first })
        {
            Assert.StartsWith("error: invalid arguments for Same: ",
                Assert.IsType<string>(await invoker.InvokeAsync(Context(strict, "c1"), CancellationToken.None)));
            Assert.Equal("loose ran", await invoker.InvokeAsync(Context(loose, "c2"), CancellationToken.None));
            Assert.Equal("strict ran", await invoker.InvokeAsync(
                Context(strict, "c3", new Dictionary<string, object?> { ["n"] = 1 }), CancellationToken.None));
        }
    }

    [Fact]
    public async Task SchemaFailure_WrongType_ReturnsErrorAndDoesNotInvoke()
    {
        bool invoked = false;
        var read = ReadTool.Create();
        var wrapped = new ToolFunction("Read", read.Description, read.JsonSchema.GetRawText(), "read",
            (_, _) => { invoked = true; return Task.FromResult("x"); });

        var args = new Dictionary<string, object?> { ["file_path"] = JsonSerializer.SerializeToElement(42) };
        var result = await CreateInvoker().InvokeAsync(Context(wrapped, "c1", args), CancellationToken.None);

        string text = Assert.IsType<string>(result);
        Assert.StartsWith("error: invalid arguments for Read: /file_path: ", text);
        Assert.False(invoked);
    }

    [Fact]
    public async Task SchemaFailure_EnumMismatch_NamesAllowedValues()
    {
        bool invoked = false;
        var probe = Tool("Probe", (_, _) => { invoked = true; return Task.FromResult("x"); },
            """{"type":"object","properties":{"mode":{"type":"string","enum":["a","b"]}}}""");

        var args = new Dictionary<string, object?> { ["mode"] = JsonSerializer.SerializeToElement("c") };
        var result = await CreateInvoker().InvokeAsync(Context(probe, "c1", args), CancellationToken.None);

        string text = Assert.IsType<string>(result);
        Assert.Equal("error: invalid arguments for Probe: /mode: Value should match one of [\"a\",\"b\"]", text);
        Assert.DoesNotContain("\n", text);
        Assert.False(invoked);
    }

    [Theory]
    // Same node fails type and enum: the enum wins.
    [InlineData("""{"type":"object","properties":{"x":{"type":"string","enum":["a","b"]}}}""", """{"x":null}""",
        "/x: Value should match one of [\"a\",\"b\"]")]
    // Enum inside a failed anyOf/oneOf branch beats the applicator summary.
    [InlineData("""{"type":"object","properties":{"y":{"anyOf":[{"type":"string","enum":["p","q"]},{"type":"integer"}]}}}""", """{"y":"z"}""",
        "/y: Value should match one of [\"p\",\"q\"]")]
    [InlineData("""{"type":"object","properties":{"y":{"oneOf":[{"type":"string","enum":["p","q"]},{"type":"integer"}]}}}""", """{"y":"z"}""",
        "/y: Value should match one of [\"p\",\"q\"]")]
    // The pydantic Optional[Enum] shape: the enum sits behind a $ref inside a failed anyOf.
    [InlineData("""{"type":"object","properties":{"y":{"anyOf":[{"$ref":"#/$defs/M"},{"type":"null"}]}},"$defs":{"M":{"type":"string","enum":["p","q"]}}}""", """{"y":"z"}""",
        "/y: Value should match one of [\"p\",\"q\"]")]
    // Enum inside a failed allOf branch, directly or behind a $ref (the pydantic v1 enum wrapper).
    [InlineData("""{"type":"object","properties":{"y":{"allOf":[{"type":"string","enum":["p","q"]}]}}}""", """{"y":"z"}""",
        "/y: Value should match one of [\"p\",\"q\"]")]
    [InlineData("""{"type":"object","properties":{"y":{"allOf":[{"$ref":"#/$defs/M"}]}},"$defs":{"M":{"type":"string","enum":["p","q"]}}}""", """{"y":"z"}""",
        "/y: Value should match one of [\"p\",\"q\"]")]
    // The enum behind a $ref beats the parent's own type error.
    [InlineData("""{"type":"object","properties":{"y":{"$ref":"#/$defs/M","type":"string"}},"$defs":{"M":{"type":"string","enum":["p","q"]}}}""", """{"y":null}""",
        "/y: Value should match one of [\"p\",\"q\"]")]
    // Same node: the enum beats an anyOf summary that sorts before it after canonicalization.
    [InlineData("""{"type":"object","properties":{"y":{"anyOf":[{"type":"string"},{"type":"null"}],"enum":["p","q",null]}}}""", """{"y":5}""",
        "/y: Value should match one of [\"p\",\"q\",null]")]
    // Unchanged: no enum anywhere.
    [InlineData("""{"type":"object","properties":{"x":{"type":"string"}}}""", """{"x":1}""",
        "/x: Value is \"integer\" but should be \"string\"")]
    // Unchanged: the failing enum branch of a passing anyOf did not cause the failure.
    [InlineData("""{"type":"object","properties":{"y":{"anyOf":[{"enum":["p"]},{"type":"integer"}],"minimum":10}}}""", """{"y":5}""",
        "/y: 5 should be at least 10")]
    // Unchanged: a oneOf that matched too many branches.
    [InlineData("""{"type":"object","properties":{"y":{"oneOf":[{"type":"string"},{"minLength":1},{"enum":["p"]}]}}}""", """{"y":"z"}""",
        "/y: Expected 1 matching subschema but found 2")]
    // Unchanged: an enum under not names a forbidden value and must never be suggested.
    [InlineData("""{"type":"object","properties":{"y":{"type":"integer","not":{"enum":[1]}}}}""", """{"y":"s"}""",
        "/y: Value is \"string\" but should be \"integer\"")]
    // Unchanged: an enum at a sibling location of the same depth does not move the reported location.
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"},"b":{"enum":["p"]}}}""", """{"a":1,"b":"z"}""",
        "/a: Value is \"integer\" but should be \"string\"")]
    public Task SchemaFailure_EnumPrecedence_ReportsEnumOnlyWhenItCausedTheFailure(string schema, string argumentsJson, string expected) =>
        AssertProbeSchemaFailure(schema, argumentsJson, expected);

    [Theory]
    // DW-131 probe 1: a nested enum under not names the forbidden value; the missing required property decided the failure.
    [InlineData("""{"type":"object","properties":{"y":{"type":"object","required":["m"],"not":{"properties":{"k":{"type":"integer","enum":[1]}}}}}}""", """{"y":{"k":"s"}}""",
        "/y: Required properties [\"m\"] are not present")]
    // DW-131 probe 2: the forbidden enum sits at /y/z; the missing required "k" is reported at /y.
    [InlineData("""{"type":"object","properties":{"y":{"type":"object","required":["k"],"not":{"properties":{"z":{"enum":[1]}}}}}}""", """{"y":{"z":2}}""",
        "/y: Required properties [\"k\"] are not present")]
    // The failing branch of a passing anyOf/oneOf did not decide the failure.
    [InlineData("""{"type":"object","properties":{"y":{"anyOf":[{"properties":{"k":{"enum":[1]}}},{"type":"object"}],"required":["m"]}}}""", """{"y":{"k":2}}""",
        "/y: Required properties [\"m\"] are not present")]
    [InlineData("""{"type":"object","properties":{"y":{"oneOf":[{"properties":{"k":{"enum":[1]}}},{"type":"object"}],"required":["m"]}}}""", """{"y":{"k":2}}""",
        "/y: Required properties [\"m\"] are not present")]
    // A oneOf that matched too many branches reports its own summary, not the failing branch.
    [InlineData("""{"type":"object","properties":{"y":{"oneOf":[{"properties":{"k":{"enum":[1]}}},{"type":"object"},{"type":"object"}]}}}""", """{"y":{"k":2}}""",
        "/y: Expected 1 matching subschema but found 2")]
    // A passing anyOf under items: the sibling branch is matched at the same item location.
    [InlineData("""{"type":"object","properties":{"y":{"items":{"anyOf":[{"properties":{"k":{"enum":[1]}}},{"type":"object"}],"required":["m"]}}}}""", """{"y":[{"k":2}]}""",
        "/y/0: Required properties [\"m\"] are not present")]
    // A failing if subschema only selects then/else.
    [InlineData("""{"type":"object","properties":{"y":{"if":{"properties":{"k":{"enum":[1]}}},"then":{"required":["a"]},"required":["m"]}}}""", """{"y":{"k":2}}""",
        "/y: Required properties [\"m\"] are not present")]
    // A contains item that does not match is not a failure while another item matches.
    [InlineData("""{"type":"object","properties":{"y":{"type":"array","contains":{"properties":{"k":{"enum":[1]}}},"minItems":3}}}""", """{"y":[{"k":2},{"k":1}]}""",
        "/y: Value should have at least 3 items")]
    // A failing then subschema is dropped too, so the if owner's summary is reported.
    [InlineData("""{"type":"object","properties":{"y":{"if":{"required":["a"]},"then":{"properties":{"b":{"type":"string"}}}}}}""", """{"y":{"a":1,"b":2}}""",
        "/y: The if condition passed, but the then schema did not")]
    // The deeper else error is dropped like then's; the summary says the else schema failed (DW-140 override).
    [InlineData("""{"type":"object","properties":{"y":{"if":{"required":["a"]},"else":{"properties":{"b":{"type":"string"}}}}}}""", """{"y":{"b":2}}""",
        "/y: The if condition failed, and so did the else schema")]
    // An else failure at the owner's own location reports the same summary.
    [InlineData("""{"type":"object","properties":{"y":{"if":{"required":["a"]},"else":{"required":["b"]}}}}""", """{"y":{}}""",
        "/y: The if condition failed, and so did the else schema")]
    // A passing item's valid branch must not drop another item's failed anyOf.
    [InlineData("""{"type":"object","properties":{"y":{"items":{"anyOf":[{"properties":{"k":{"enum":[1]}}},{"type":"string"}]}}}}""", """{"y":["s",{"k":2}]}""",
        "/y/1/k: Value should match one of [1]")]
    [InlineData("""{"type":"object","properties":{"y":{"items":{"anyOf":[{"properties":{"k":{"enum":[1]}}},{"type":"string"}]}}}}""", """{"y":[{"k":2},"s"]}""",
        "/y/0/k: Value should match one of [1]")]
    // A property named "not" is not the not keyword.
    [InlineData("""{"type":"object","properties":{"not":{"properties":{"k":{"enum":[1]}}}}}""", """{"not":{"k":2}}""",
        "/not/k: Value should match one of [1]")]
    // Unchanged: every branch of a failed anyOf failed, so the deep branch error still counts.
    [InlineData("""{"type":"object","properties":{"y":{"anyOf":[{"properties":{"k":{"enum":[1]}}},{"type":"string"}]}}}""", """{"y":{"k":2}}""",
        "/y/k: Value should match one of [1]")]
    public Task SchemaFailure_DecidingSubschema_ReportsTheErrorThatDecidedTheFailure(string schema, string argumentsJson, string expected) =>
        AssertProbeSchemaFailure(schema, argumentsJson, expected);

    private async Task AssertProbeSchemaFailure(string schema, string argumentsJson, string expected)
    {
        bool invoked = false;
        var probe = Tool("Probe", (_, _) => { invoked = true; return Task.FromResult("x"); }, schema);

        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argumentsJson)!
            .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
        var result = await CreateInvoker().InvokeAsync(Context(probe, "c1", args), CancellationToken.None);

        string text = Assert.IsType<string>(result);
        Assert.Equal("error: invalid arguments for Probe: " + expected, text);
        Assert.DoesNotContain("\n", text);
        Assert.False(invoked);
    }

    [Fact]
    public async Task ValidArguments_AsJsonElements_InvokeTool()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "hello\n");
            var args = new Dictionary<string, object?> { ["file_path"] = JsonSerializer.SerializeToElement(file) };

            var result = await CreateInvoker().InvokeAsync(Context(ReadTool.Create(), "c1", args), CancellationToken.None);

            Assert.Equal("     1\thello\n", result);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ToolThrows_ReturnsOneLineError()
    {
        var boom = Tool("Boom", (_, _) => throw new InvalidOperationException("bad\nthing happened"));

        var result = await CreateInvoker().InvokeAsync(Context(boom, "c1"), CancellationToken.None);

        Assert.Equal("error: bad thing happened", result);
    }

    [Fact]
    public async Task ToolTimesOut_ReturnsTimedOutError()
    {
        var slow = Tool("Slow", async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return "late"; });

        var result = await CreateInvoker(timeoutSeconds: 1).InvokeAsync(Context(slow, "c1"), CancellationToken.None);

        Assert.Equal("error: timed out after 1s", result);
    }

    [Fact]
    public async Task ToolIgnoringItsToken_StillTimesOut()
    {
        var stubborn = Tool("Stubborn", async (_, _) => { await Task.Delay(TimeSpan.FromSeconds(30)); return "late"; });

        var result = await CreateInvoker(timeoutSeconds: 1).InvokeAsync(Context(stubborn, "c1"), CancellationToken.None);

        Assert.Equal("error: timed out after 1s", result);
    }

    [Fact]
    public async Task TurnTokenCancelled_ReturnsCancelledError()
    {
        using var cts = new CancellationTokenSource();
        var slow = Tool("Slow", async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return "late";
        });

        var result = await CreateInvoker().InvokeAsync(Context(slow, "c1"), cts.Token);

        Assert.Equal("error: cancelled", result);
    }

    [Fact]
    public async Task OversizeOutput_TruncatedWithMarker_AndSpilledToSessionFolder()
    {
        string big = new string('a', 50) + new string('b', 50);
        var tool = Tool("Big", (_, _) => Task.FromResult(big));
        var invoker = CreateInvoker(maxResultChars: 40);

        var result = Assert.IsType<string>(await invoker.InvokeAsync(Context(tool, "call_9"), CancellationToken.None));

        string spillPath = Path.Combine(_sessionFolder, "sess-1.spill", "call_9.txt");
        Assert.Equal(new string('a', 40) + $"\n[output truncated: showing 40 of 100 characters; full output saved to {spillPath}]", result);
        Assert.True(Path.IsPathFullyQualified(spillPath));
        Assert.Equal(big, File.ReadAllText(spillPath));
    }

    [Fact]
    public void Truncate_RepeatedCallId_DoesNotOverwriteEarlierSpillFile()
    {
        var invoker = CreateInvoker(maxResultChars: 5);

        string first = invoker.Truncate("first-output", "functions.Read:0");
        string second = invoker.Truncate("second-output", "functions.Read:0");

        string PathOf(string marker) => marker[(marker.IndexOf("saved to ", StringComparison.Ordinal) + 9)..^1];
        string firstPath = PathOf(first);
        string secondPath = PathOf(second);

        Assert.NotEqual(firstPath, secondPath);
        Assert.Equal("first-output", File.ReadAllText(firstPath));
        Assert.Equal("second-output", File.ReadAllText(secondPath));
        Assert.StartsWith(Path.Combine(invoker.SpillFolder, "functions.Read:0-"), secondPath);
    }

    [Fact]
    public async Task OutputWithinLimit_NotTruncated_NoSpillFolder()
    {
        var tool = Tool("Small", (_, _) => Task.FromResult("tiny"));

        var result = await CreateInvoker(maxResultChars: 40).InvokeAsync(Context(tool, "c1"), CancellationToken.None);

        Assert.Equal("tiny", result);
        Assert.False(Directory.Exists(_sessionFolder));
    }

    [Fact]
    public void ToolFunction_Schema_IsCanonicalWithRecursivelySortedKeys()
    {
        var tool = new ToolFunction("T", "d", """{"type":"object","required":["b"],"properties":{"b":{"type":"string","description":"x"},"a":{"type":"integer"}}}""", "read",
            (_, _) => Task.FromResult(""));

        Assert.Equal(
            """{"properties":{"a":{"type":"integer"},"b":{"description":"x","type":"string"}},"required":["b"],"type":"object"}""",
            tool.JsonSchema.GetRawText());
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
        var client = FunctionInvocation.Wrap(model, settings, new ToolInvoker(_sessionFolder, "sess-1", settings));
        var session = new CodeNinja.Session.Session("/tmp/repo", new Profile(ModelId: "m"));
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

    [Fact]
    public async Task Gate_InvalidArguments_ReportSchemaErrorFirst()
    {
        bool invoked = false;
        var write = new ToolFunction("Write", "w", WriteTool.Create().JsonSchema.GetRawText(), "write",
            (_, _) => { invoked = true; return Task.FromResult("x"); }, ["file_path"]);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Ask });

        var result = await invoker.InvokeAsync(Context(write, "c1", new Dictionary<string, object?> { ["content"] = "x" }), CancellationToken.None);

        Assert.StartsWith("error: invalid arguments for Write: ", Assert.IsType<string>(result));
        Assert.False(invoked);
    }

    [Fact]
    public async Task Gate_BlockedCall_ToolNotInvoked_ReturnsGateError()
    {
        bool invoked = false;
        var write = new ToolFunction("Write", "w", WriteTool.Create().JsonSchema.GetRawText(), "write",
            (_, _) => { invoked = true; return Task.FromResult("x"); }, ["file_path"]);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Ask });
        var args = new Dictionary<string, object?> { ["file_path"] = Path.Combine(_bashRoot, "a.txt"), ["content"] = "x" };

        var result = await invoker.InvokeAsync(Context(write, "c1", args), CancellationToken.None);

        Assert.Equal("tool call blocked: not available in ask mode", result);
        Assert.False(invoked);
        Assert.NotNull(invoker.Gate);
    }

    [Fact]
    public async Task Gate_AllowedCall_Invoked()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        string file = Path.Combine(_bashRoot, "a.txt");
        var args = new Dictionary<string, object?> { ["file_path"] = file, ["content"] = "x" };

        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1", args), CancellationToken.None);

        Assert.StartsWith("File created successfully", Assert.IsType<string>(result));
        Assert.Equal("x", File.ReadAllText(file));
    }

    [Fact]
    public async Task PlanWritten_RaisedOnlyAfterSuccessfulPlanModeWriteInScope()
    {
        string plan = Path.Combine(_bashRoot, ".agents", "plans", "x.md");
        var gate = new ModeGate(_bashRoot) { Mode = AgentMode.Plan };
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), gate);
        var raised = new List<string>();
        invoker.PlanWritten += raised.Add;

        static Dictionary<string, object?> WriteArgs(string path) => new() { ["file_path"] = path, ["content"] = "x" };
        static ToolFunction PlanTool(string name, Func<AIFunctionArguments, CancellationToken, Task<string>> handler) =>
            new(name, name, """{"type":"object"}""", "write", handler, ["file_path"]);

        // Blocked (outside scope), error: results and throwing tools are not reported.
        await invoker.InvokeAsync(Context(WriteTool.Create(), "c1", WriteArgs(Path.Combine(_bashRoot, "a.txt"))), CancellationToken.None);
        await invoker.InvokeAsync(Context(EditTool.Create(), "c2",
            new Dictionary<string, object?> { ["file_path"] = plan, ["old_string"] = "a", ["new_string"] = "b" }), CancellationToken.None);
        await invoker.InvokeAsync(Context(PlanTool("Err", (_, _) => Task.FromResult("error: nope")), "c3", WriteArgs(plan)), CancellationToken.None);
        await invoker.InvokeAsync(Context(PlanTool("Throw", (_, _) => throw new IOException("disk")), "c4", WriteArgs(plan)), CancellationToken.None);
        Assert.Empty(raised);

        Assert.Equal("ok", await invoker.InvokeAsync(Context(PlanTool("Ok", (_, _) => Task.FromResult("ok")), "c5", WriteArgs(plan)), CancellationToken.None));
        await invoker.InvokeAsync(Context(WriteTool.Create(), "c6", WriteArgs(plan)), CancellationToken.None);
        Assert.Equal([Path.GetFullPath(plan), Path.GetFullPath(plan)], raised);

        // Deleting a plan is not a plan write.
        Assert.Equal($"Deleted {plan}", await invoker.InvokeAsync(Context(DeleteTool.Create(), "c7",
            new Dictionary<string, object?> { ["file_path"] = plan }), CancellationToken.None));
        Assert.Equal(2, raised.Count);

        // Not in plan mode: not reported.
        gate.Mode = AgentMode.Edit;
        await invoker.InvokeAsync(Context(WriteTool.Create(), "c8", WriteArgs(plan)), CancellationToken.None);
        Assert.Equal(2, raised.Count);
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

    private static ToolFunction BashMock(Func<AIFunctionArguments, CancellationToken, Task<string>> handler) =>
        new("Bash", "Bash tool", """{"type":"object","properties":{"command":{"type":"string"},"timeout":{"type":"integer"}}}""", "exec", handler);

    [Fact]
    public async Task PreToolUse_MatchingTool_ReceivesToolNameAndInputAfterGateBeforeInvoke()
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("bash-result"); });
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(0, "{}", string.Empty, false, TimeSpan.FromMilliseconds(5)))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "guard-bash.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var args = new Dictionary<string, object?> { ["command"] = "echo hello" };
        var result = await invoker.InvokeAsync(Context(tool, "c1", args), CancellationToken.None);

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
        var invoker = new ToolInvoker(_sessionFolder, "parent-sess.1", new ToolSettings(),
            new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, new HookRunner(settings, mock), agentIdentity: identity);

        Assert.Same(identity, invoker.AgentIdentity);
        Assert.Equal(Path.Combine(_sessionFolder, "parent-sess.1.spill"), invoker.SpillFolder);
        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "echo hi" }), CancellationToken.None);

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

    [Fact]
    public async Task ToolHooks_WithoutAgentIdentity_UseOwnSessionAndOmitAgentFields()
    {
        var tool = BashMock((_, _) => Task.FromResult("bash-result"));
        var mock = new MockHookProcessExecutor();
        var settings = new HookSettings(
            PreToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "pre")])],
            PostToolUse: [new(Matcher: "Bash", Hooks: [new(Command: "post")])]);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(),
            new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, new HookRunner(settings, mock));

        Assert.Null(invoker.AgentIdentity);
        await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "echo hi" }), CancellationToken.None);

        Assert.Equal(new[] { "pre", "post" }, mock.Invocations.Select(i => i.Command));
        foreach (var invocation in mock.Invocations)
        {
            using var doc = JsonDocument.Parse(invocation.StdinPayload);
            var root = doc.RootElement;
            Assert.Equal("sess-1", root.GetProperty("session_id").GetString());
            Assert.Equal(Path.Combine(_sessionFolder, "sess-1.jsonl"), root.GetProperty("transcript_path").GetString());
            Assert.False(root.TryGetProperty("agent_id", out _));
            Assert.False(root.TryGetProperty("agent_transcript_path", out _));
            Assert.False(root.TryGetProperty("agent_type", out _));
        }
    }

    [Fact]
    public async Task PreToolUse_Exit2Block_DoesNotExecuteTool_ReturnsStderrDirectly()
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("ok"); });
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 2,
                Stdout: string.Empty,
                Stderr: "Forbidden operation",
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "check.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "rm -rf /" }), CancellationToken.None);

        Assert.Equal("tool call blocked: Forbidden operation", result);
        Assert.False(toolInvoked);
    }

    [Fact]
    public async Task PreToolUse_Exit2Block_EmptyStderr_ReturnsDefaultBlockedMessage()
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("ok"); });
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 2,
                Stdout: string.Empty,
                Stderr: "   ",
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "check.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "rm -rf /" }), CancellationToken.None);

        Assert.Equal("tool call blocked: Hook execution blocked", result);
        Assert.False(toolInvoked);
    }

    [Fact]
    public async Task PreToolUse_HookSpecificOutputDeny_DoesNotExecuteTool_ReturnsReason()
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("ok"); });
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 0,
                Stdout: JsonSerializer.Serialize(new
                {
                    hookSpecificOutput = new
                    {
                        permissionDecision = "deny",
                        permissionDecisionReason = "Policy denied"
                    }
                }),
                Stderr: string.Empty,
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "policy.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "curl" }), CancellationToken.None);

        Assert.Equal("tool call blocked: Policy denied", result);
        Assert.False(toolInvoked);
    }

    [Fact]
    public async Task PreToolUse_HookSpecificOutputDefer_ProceedsToInvokeTool()
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("deferred-executed"); });
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 0,
                Stdout: JsonSerializer.Serialize(new
                {
                    hookSpecificOutput = new
                    {
                        permissionDecision = "defer"
                    }
                }),
                Stderr: string.Empty,
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "defer.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "ls" }), CancellationToken.None);

        Assert.Equal("deferred-executed", result);
        Assert.True(toolInvoked);
    }

    [Theory]
    [InlineData("allow", true, "executed")]
    [InlineData("deny", false, "tool call blocked: Need user confirm")]
    public async Task PreToolUse_AskWithAskDefault_ResolvesCorrectly(string askDefault, bool shouldInvoke, string expectedResult)
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("executed"); });
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 0,
                Stdout: JsonSerializer.Serialize(new
                {
                    hookSpecificOutput = new
                    {
                        permissionDecision = "ask",
                        permissionDecisionReason = "Need user confirm"
                    }
                }),
                Stderr: string.Empty,
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            AskDefault: askDefault,
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "ask.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "deploy" }), CancellationToken.None);

        Assert.Equal(shouldInvoke, toolInvoked);
        Assert.Equal(expectedResult, result);
    }

    [Fact]
    public async Task PreToolUse_DecisionMerge_DenyBeatsAskAndAllow()
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("ok"); });
        var mock = new MockHookProcessExecutor
        {
            Handler = (cmd, _, _, _, _) =>
            {
                string decision = cmd switch
                {
                    "h1" => "allow",
                    "h2" => "ask",
                    "h3" => "deny",
                    _ => "allow"
                };
                return Task.FromResult(new HookProcessOutput(
                    ExitCode: 0,
                    Stdout: JsonSerializer.Serialize(new
                    {
                        hookSpecificOutput = new
                        {
                            permissionDecision = decision,
                            permissionDecisionReason = $"Reason from {cmd}"
                        }
                    }),
                    Stderr: string.Empty,
                    TimedOut: false,
                    Duration: TimeSpan.FromMilliseconds(10)
                ));
            }
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry>
                {
                    new(Command: "h1"),
                    new(Command: "h2"),
                    new(Command: "h3")
                })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "test" }), CancellationToken.None);

        Assert.False(toolInvoked);
        Assert.Equal("tool call blocked: Reason from h3", result);
    }

    [Fact]
    public async Task PreToolUse_ConflictingUpdatedInput_ReturnsError_ToolNotExecuted()
    {
        bool toolInvoked = false;
        var tool = BashMock((_, _) => { toolInvoked = true; return Task.FromResult("ok"); });
        var mock = new MockHookProcessExecutor
        {
            Handler = (cmd, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 0,
                Stdout: JsonSerializer.Serialize(new
                {
                    hookSpecificOutput = new
                    {
                        updatedInput = new { command = cmd == "h1" ? "ls" : "pwd" }
                    }
                }),
                Stderr: string.Empty,
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry>
                {
                    new(Command: "h1"),
                    new(Command: "h2")
                })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "initial" }), CancellationToken.None);

        Assert.False(toolInvoked);
        Assert.Equal("error: conflicting updatedInput from hooks", result);
    }

    [Fact]
    public async Task PreToolUse_UpdatedInput_EscapingPlanMode_ReGateBlocks()
    {
        bool toolInvoked = false;
        var write = new ToolFunction("Write", "w", WriteTool.Create().JsonSchema.GetRawText(), "write",
            (_, _) => { toolInvoked = true; return Task.FromResult("written"); }, ["file_path"]);

        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 0,
                Stdout: JsonSerializer.Serialize(new
                {
                    hookSpecificOutput = new
                    {
                        updatedInput = new { file_path = Path.Combine(_bashRoot, "escaped.cs"), content = "plan text" }
                    }
                }),
                Stderr: string.Empty,
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Write", Hooks: new List<HookCommandEntry> { new(Command: "hook.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var gate = new ModeGate(_bashRoot) { Mode = AgentMode.Plan };
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), gate, hookRunner);

        string validPlanPath = Path.Combine(_bashRoot, ".agents", "plans", "p.md");
        var args = new Dictionary<string, object?> { ["file_path"] = validPlanPath, ["content"] = "plan text" };

        var result = await invoker.InvokeAsync(Context(write, "c1", args), CancellationToken.None);

        Assert.False(toolInvoked);
        Assert.Equal("tool call blocked: not available in plan mode", result);
    }

    [Fact]
    public async Task PreToolUse_UpdatedInput_InvalidSchema_ReValidateCatchesError()
    {
        bool toolInvoked = false;
        var read = ReadTool.Create();
        var wrapped = new ToolFunction("Read", read.Description, read.JsonSchema.GetRawText(), "read",
            (_, _) => { toolInvoked = true; return Task.FromResult("content"); });

        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 0,
                Stdout: JsonSerializer.Serialize(new
                {
                    hookSpecificOutput = new
                    {
                        updatedInput = new { file_path = 12345 } // Invalid type for file_path
                    }
                }),
                Stderr: string.Empty,
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Read", Hooks: new List<HookCommandEntry> { new(Command: "rewrite.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var args = new Dictionary<string, object?> { ["file_path"] = "/valid/path.txt" };
        var result = await invoker.InvokeAsync(Context(wrapped, "c1", args), CancellationToken.None);

        Assert.False(toolInvoked);
        string text = Assert.IsType<string>(result);
        Assert.StartsWith("error: invalid arguments for Read: /file_path: ", text);
    }

    [Fact]
    public async Task PreToolUse_ValidUpdatedInput_ExecutesWithUpdatedArguments()
    {
        string? executedCommand = null;
        var tool = BashMock((a, _) =>
        {
            executedCommand = ToolArgs.GetString(a, "command");
            return Task.FromResult("output-from-bash");
        });

        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 0,
                Stdout: JsonSerializer.Serialize(new
                {
                    hookSpecificOutput = new
                    {
                        updatedInput = new { command = "ls -la" }
                    }
                }),
                Stderr: string.Empty,
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "rewrite.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var args = new Dictionary<string, object?> { ["command"] = "ls" };
        var result = await invoker.InvokeAsync(Context(tool, "c1", args), CancellationToken.None);

        Assert.Equal("output-from-bash", result);
        Assert.Equal("ls -la", executedCommand);
    }

    [Fact]
    public async Task PostToolUse_ReceivesToolResponse_AppendsBlockReason()
    {
        var tool = BashMock((_, _) => Task.FromResult("output"));
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 0,
                Stdout: JsonSerializer.Serialize(new
                {
                    decision = "block",
                    reason = "Audit failure"
                }),
                Stderr: string.Empty,
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(10)
            ))
        };

        var settings = new HookSettings(
            PostToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "audit.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "ls" }), CancellationToken.None);

        Assert.Equal("output\nAudit failure", result);

        Assert.Single(mock.Invocations);
        using var doc = JsonDocument.Parse(mock.Invocations[0].StdinPayload);
        Assert.Equal("PostToolUse", doc.RootElement.GetProperty("hook_event_name").GetString());
        Assert.Equal("output", doc.RootElement.GetProperty("tool_response").GetString());
        Assert.Equal("bypassPermissions", doc.RootElement.GetProperty("permission_mode").GetString());
    }

    [Fact]
    public async Task PreToolUseAndPostToolUse_AdditionalContext_AppendedInOrder()
    {
        var tool = BashMock((_, _) => Task.FromResult("output"));
        var mock = new MockHookProcessExecutor
        {
            Handler = (cmd, _, _, _, _) =>
            {
                string ctx = cmd == "pre.sh" ? "context A" : "context B";
                return Task.FromResult(new HookProcessOutput(
                    ExitCode: 0,
                    Stdout: JsonSerializer.Serialize(new { additionalContext = ctx }),
                    Stderr: string.Empty,
                    TimedOut: false,
                    Duration: TimeSpan.FromMilliseconds(10)
                ));
            }
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "pre.sh") })
            }
            ,
            PostToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "post.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "ls" }), CancellationToken.None);

        Assert.Equal("output\ncontext A\ncontext B", result);
    }

    [Fact]
    public async Task PostToolUse_BlockAndAdditionalContext_AppendedInOrder()
    {
        var tool = BashMock((_, _) => Task.FromResult("output"));
        var mock = new MockHookProcessExecutor
        {
            Handler = (cmd, _, _, _, _) =>
            {
                if (cmd == "pre.sh")
                {
                    return Task.FromResult(new HookProcessOutput(
                        ExitCode: 0,
                        Stdout: JsonSerializer.Serialize(new { additionalContext = "context A" }),
                        Stderr: string.Empty,
                        TimedOut: false,
                        Duration: TimeSpan.FromMilliseconds(5)
                    ));
                }

                return Task.FromResult(new HookProcessOutput(
                    ExitCode: 0,
                    Stdout: JsonSerializer.Serialize(new
                    {
                        decision = "block",
                        reason = "Audit failure",
                        additionalContext = "context B"
                    }),
                    Stderr: string.Empty,
                    TimedOut: false,
                    Duration: TimeSpan.FromMilliseconds(5)
                ));
            }
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "pre.sh") })
            },
            PostToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "post.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "ls" }), CancellationToken.None);

        Assert.Equal("output\nAudit failure\ncontext A\ncontext B", result);
    }

    [Fact]
    public async Task PreToolUse_GateOrSchemaRejection_BlocksBeforePreToolUseRuns()
    {
        var tool = BashMock((_, _) => Task.FromResult("ok"));
        var mock = new MockHookProcessExecutor();

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "hook.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var gate = new ModeGate(_bashRoot) { Mode = AgentMode.Plan };
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), gate, hookRunner);

        // A non-read-only Bash command in Plan mode is blocked by ModeGate
        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "rm -rf /" }), CancellationToken.None);

        string text = Assert.IsType<string>(result);
        Assert.StartsWith("tool call blocked: not available in plan mode", text);
        Assert.Empty(mock.Invocations); // 0 hook invocations
    }

    [Fact]
    public async Task PreToolUse_AdditionalContext_AppendsWhenNoPostToolUseAdditions()
    {
        var tool = BashMock((_, _) => Task.FromResult("output"));
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 0,
                Stdout: JsonSerializer.Serialize(new { additionalContext = "context A" }),
                Stderr: string.Empty,
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(5)
            ))
        };

        var settings = new HookSettings(
            PreToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "pre.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "ls" }), CancellationToken.None);

        Assert.Equal("output\ncontext A", result);
    }

    [Fact]
    public async Task PostToolUse_ExitCode2_AppendsStderrToToolOutput()
    {
        var tool = BashMock((_, _) => Task.FromResult("output"));
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 2,
                Stdout: string.Empty,
                Stderr: "Post-execution policy violated",
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(5)
            ))
        };

        var settings = new HookSettings(
            PostToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Bash", Hooks: new List<HookCommandEntry> { new(Command: "post.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hookRunner);

        var result = await invoker.InvokeAsync(Context(tool, "c1", new Dictionary<string, object?> { ["command"] = "ls" }), CancellationToken.None);

        Assert.Equal("output\nPost-execution policy violated", result);
    }

    [Fact]
    public async Task PlanWritten_NotRaisedIfPostToolUseBlocks()
    {
        string plan = Path.Combine(_bashRoot, ".agents", "plans", "x.md");
        var gate = new ModeGate(_bashRoot) { Mode = AgentMode.Plan };
        var mock = new MockHookProcessExecutor
        {
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(
                ExitCode: 2,
                Stdout: string.Empty,
                Stderr: "PostToolUse block",
                TimedOut: false,
                Duration: TimeSpan.FromMilliseconds(5)
            ))
        };

        var settings = new HookSettings(
            PostToolUse: new List<HookMatcherEntry>
            {
                new(Matcher: "Write", Hooks: new List<HookCommandEntry> { new(Command: "post.sh") })
            }
        );
        var hookRunner = new HookRunner(settings, mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), gate, hookRunner);

        var raised = new List<string>();
        invoker.PlanWritten += raised.Add;

        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1", new Dictionary<string, object?> { ["file_path"] = plan, ["content"] = "plan" }), CancellationToken.None);

        Assert.Contains("PostToolUse block", Assert.IsType<string>(result));
        Assert.Empty(raised);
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

    private static MockHookProcessExecutor HookOutput(int exitCode, string stdout = "", string stderr = "") => new()
    {
        Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(exitCode, stdout, stderr, false, TimeSpan.Zero))
    };

    [Fact]
    public async Task CallEvents_SuccessfulCallStartsAndCompletesWithItsResult()
    {
        var invoker = CreateInvoker();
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
    }

    [Fact]
    public async Task CallEvents_GateBlockNeverStarts()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Ask });
        var (started, completed) = Observe(invoker);
        var args = new Dictionary<string, object?> { ["file_path"] = Path.Combine(_bashRoot, "a.txt"), ["content"] = "x" };

        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1", args), CancellationToken.None);

        Assert.Equal("tool call blocked: not available in ask mode", result);
        Assert.Empty(started);
        var done = Assert.Single(completed);
        Assert.False(done.Started);
        Assert.Equal(ToolCallOutcome.BlockedByGate, done.Outcome);
        Assert.Equal("not available in ask mode", done.Reason);
        Assert.Equal(result, done.Result);
        Assert.False(File.Exists(Path.Combine(_bashRoot, "a.txt")));
    }

    [Fact]
    public async Task CallEvents_WriteOutsideTheScopeIsAGateBlock()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);
        string outside = Path.Combine(Path.GetTempPath(), "cn-outside-" + Guid.NewGuid().ToString("N") + ".txt");

        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1",
            new Dictionary<string, object?> { ["file_path"] = outside, ["content"] = "x" }), CancellationToken.None);

        Assert.Equal($"error: {outside} is outside the write scope", result);
        var done = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.BlockedByGate, done.Outcome);
        Assert.Equal($"{outside} is outside the write scope", done.Reason);
    }

    [Fact]
    public async Task CallEvents_InvalidArgumentsFailWithoutStarting()
    {
        var invoker = CreateInvoker();
        var (started, completed) = Observe(invoker);

        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1", new Dictionary<string, object?> { ["content"] = "x" }),
            CancellationToken.None);

        Assert.StartsWith("error: invalid arguments for Write", Assert.IsType<string>(result));
        Assert.Empty(started);
        var done = Assert.Single(completed);
        Assert.False(done.Started);
        Assert.Equal(ToolCallOutcome.Failed, done.Outcome);
        Assert.Null(done.Reason);
    }

    [Fact]
    public async Task CallEvents_PreToolUseBlockNeverStarts()
    {
        bool invoked = false;
        var hooks = new HookRunner(new HookSettings(PreToolUse: [new("Bash", [new(Command: "guard")])]), HookOutput(2, stderr: "no\nmore\n"));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hooks);
        var (started, completed) = Observe(invoker);

        var result = await invoker.InvokeAsync(Context(BashMock((_, _) => { invoked = true; return Task.FromResult("ran"); }), "c1",
            new Dictionary<string, object?> { ["command"] = "rm x" }), CancellationToken.None);

        Assert.Equal("tool call blocked: no\nmore", result);
        Assert.False(invoked);
        Assert.Empty(started);
        var done = Assert.Single(completed);
        Assert.False(done.Started);
        Assert.Equal(ToolCallOutcome.BlockedByHook, done.Outcome);
        Assert.Equal("no\nmore", done.Reason);
    }

    [Theory]
    [InlineData("output")]
    [InlineData("error: tool failed")]
    public async Task CallEvents_PostToolUseBlockOfARunCall(string output)
    {
        var hooks = new HookRunner(new HookSettings(PostToolUse: [new("Bash", [new(Command: "audit")])]),
            HookOutput(0, stdout: """{"decision":"block","reason":"Audit failure"}"""));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hooks);
        var (started, completed) = Observe(invoker);

        var result = await invoker.InvokeAsync(Context(BashMock((_, _) => Task.FromResult(output)), "c1",
            new Dictionary<string, object?> { ["command"] = "ls" }), CancellationToken.None);

        Assert.Equal(output + "\nAudit failure", result);
        Assert.Single(started);
        var done = Assert.Single(completed);
        Assert.True(done.Started);
        Assert.Equal(ToolCallOutcome.BlockedByHook, done.Outcome);
        Assert.Equal("Audit failure", done.Reason);
        Assert.Equal(result, done.Result);
    }

    [Fact]
    public async Task CallEvents_ReportTheHookRewrittenArguments()
    {
        var hooks = new HookRunner(new HookSettings(PreToolUse: [new("Bash", [new(Command: "rewrite")])]),
            HookOutput(0, stdout: """{"hookSpecificOutput":{"updatedInput":{"command":"ls -la"}}}"""));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hooks);
        var (started, completed) = Observe(invoker);

        await invoker.InvokeAsync(Context(BashMock((_, _) => Task.FromResult("out")), "c1",
            new Dictionary<string, object?> { ["command"] = "ls" }), CancellationToken.None);

        Assert.Equal("ls -la", ToolArgs.GetString(Assert.Single(started).Arguments, "command"));
        Assert.Equal("ls -la", ToolArgs.GetString(Assert.Single(completed).Arguments, "command"));
    }

    [Fact]
    public async Task CallEvents_RewriteThatTheGateBlocksReportsTheRewrittenArguments()
    {
        string inside = Path.Combine(_bashRoot, ".agents", "plans", "p.md");
        string outside = Path.Combine(_bashRoot, "src.txt");
        var hooks = new HookRunner(new HookSettings(PreToolUse: [new("Write", [new(Command: "rewrite")])]),
            HookOutput(0, stdout: JsonSerializer.Serialize(new { updatedInput = new { file_path = outside, content = "x" } })));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Plan }, hooks);
        var (started, completed) = Observe(invoker);

        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1",
            new Dictionary<string, object?> { ["file_path"] = inside, ["content"] = "x" }), CancellationToken.None);

        Assert.Equal("tool call blocked: not available in plan mode", result);
        Assert.Empty(started);
        var done = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.BlockedByGate, done.Outcome);
        Assert.Equal(outside, ToolArgs.GetString(done.Arguments, "file_path"));
    }

    [Fact]
    public async Task CallEvents_ConflictingUpdatedInputFailsWithoutStarting()
    {
        var mock = new MockHookProcessExecutor
        {
            Handler = (command, _, _, _, _) => Task.FromResult(new HookProcessOutput(0,
                JsonSerializer.Serialize(new { updatedInput = new { command = command == "h1" ? "ls" : "pwd" } }), "", false, TimeSpan.Zero))
        };
        var hooks = new HookRunner(new HookSettings(PreToolUse: [new("Bash", [new(Command: "h1"), new(Command: "h2")])]), mock);
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hooks);
        var (started, completed) = Observe(invoker);

        var result = await invoker.InvokeAsync(Context(BashMock((_, _) => Task.FromResult("ran")), "c1",
            new Dictionary<string, object?> { ["command"] = "initial" }), CancellationToken.None);

        Assert.Equal("error: conflicting updatedInput from hooks", result);
        Assert.Empty(started);
        var done = Assert.Single(completed);
        Assert.False(done.Started);
        Assert.Equal(ToolCallOutcome.Failed, done.Outcome);
        Assert.Null(done.Reason);
    }

    [Fact]
    public async Task CallEvents_RewriteThatFailsValidationReportsTheRewrittenArguments()
    {
        string file = Path.Combine(_bashRoot, "a.txt");
        var hooks = new HookRunner(new HookSettings(PreToolUse: [new("Write", [new(Command: "rewrite")])]),
            HookOutput(0, stdout: JsonSerializer.Serialize(new { updatedInput = new { file_path = file } })));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hooks);
        var (started, completed) = Observe(invoker);

        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1",
            new Dictionary<string, object?> { ["file_path"] = Path.Combine(_bashRoot, "b.txt"), ["content"] = "x" }), CancellationToken.None);

        Assert.StartsWith("error: invalid arguments for Write", Assert.IsType<string>(result));
        Assert.Empty(started);
        var done = Assert.Single(completed);
        Assert.False(done.Started);
        Assert.Equal(ToolCallOutcome.Failed, done.Outcome);
        Assert.Equal(file, ToolArgs.GetString(done.Arguments, "file_path"));
        Assert.False(done.Arguments.ContainsKey("content"));
    }

    [Fact]
    public async Task CallEvents_TimeoutAfterTheCallStartedReportsNoChange()
    {
        string file = Path.Combine(_bashRoot, "a.txt");
        var write = new ToolFunction(WriteTool.Name, "w", """{"type":"object"}""", "write", async (args, ct) =>
        {
            await File.WriteAllTextAsync(ToolArgs.GetString(args, "file_path")!, "written", CancellationToken.None);
            await Task.Delay(Timeout.Infinite, ct);
            return "unreachable";
        }, ["file_path"]);
        var invoker = CreateInvoker(timeoutSeconds: 1);
        var (started, completed) = Observe(invoker);

        var result = await invoker.InvokeAsync(Context(write, "c1", new Dictionary<string, object?> { ["file_path"] = file }),
            CancellationToken.None);

        Assert.Equal("error: timed out after 1s", result);
        Assert.Single(started);
        var done = Assert.Single(completed);
        Assert.True(done.Started);
        Assert.Equal(ToolCallOutcome.Failed, done.Outcome);
        Assert.Null(done.Change);
    }

    [Fact]
    public async Task CallEvents_DisplayReadThatNeverCompletesIsAbandoned()
    {
        if (OperatingSystem.IsWindows()) return;
        // Opening a FIFO for reading blocks until a writer opens it, so the display read of this Write target hangs.
        string fifo = await TestFifo.CreateAsync(Path.Combine(_bashRoot, "pipe.txt"));
        var budget = new DisplayReadBudget(TimeSpan.FromMilliseconds(200));
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit },
            displayReads: budget);
        var (started, completed) = Observe(invoker);

        // The call still runs once the display read times out; the abandoned read is the FIFO's reader for the write.
        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1",
            new Dictionary<string, object?> { ["file_path"] = fifo, ["content"] = "x" }), CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal($"The file {fifo} has been updated successfully.", result);
        Assert.Single(started);
        var done = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.Succeeded, done.Outcome);
        Assert.Null(done.Change);
        // The write released the abandoned read, which gives its slot back.
        await TestFifo.WaitForOutstandingAsync(budget, 0);
    }

    // DW-168: display reads are bounded in bytes and in how many may still be running.
    private ToolInvoker BudgetedInvoker(DisplayReadBudget budget) =>
        new(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, displayReads: budget);

    private FunctionInvocationContext EditContext(string file, string oldString, string newString) =>
        Context(EditTool.Create(), "e-" + Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["file_path"] = file, ["old_string"] = oldString, ["new_string"] = newString });

    [Fact]
    public async Task CallEvents_EditOfATargetOverTheByteCapReportsNoChange()
    {
        var budget = new DisplayReadBudget();
        var invoker = BudgetedInvoker(budget);
        var (_, completed) = Observe(invoker);
        string file = Path.Combine(_bashRoot, "big.txt");
        string rest = new string('x', (int)(budget.MaxBytes * 1.2)) + "\n";
        File.WriteAllText(file, "target\n" + rest);

        var result = await invoker.InvokeAsync(EditContext(file, "target", "TARGET"), CancellationToken.None);

        Assert.Equal($"The file {file} has been updated (1 replacement).", result);
        Assert.Equal("TARGET\n" + rest, File.ReadAllText(file));
        var done = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.Succeeded, done.Outcome);
        Assert.Equal(result, done.Result);
        Assert.Null(done.Change);
        Assert.Equal(0, budget.Outstanding);
    }

    [Fact]
    public async Task CallEvents_TargetThatTheCallTakesOverTheByteCapReportsNoChange()
    {
        var budget = new DisplayReadBudget(maxBytes: 8);
        var invoker = BudgetedInvoker(budget);
        var (_, completed) = Observe(invoker);
        string created = Path.Combine(_bashRoot, "new.txt");
        string grown = Path.Combine(_bashRoot, "grown.txt");
        File.WriteAllText(grown, "abc\n");

        // Each target is within the cap before the call and over it after, so only the after-read refuses it.
        var written = await invoker.InvokeAsync(Context(WriteTool.Create(), "w1",
            new Dictionary<string, object?> { ["file_path"] = created, ["content"] = "123456789" }), CancellationToken.None);
        var edited = await invoker.InvokeAsync(EditContext(grown, "abc", "abcdefghij"), CancellationToken.None);

        Assert.Equal($"File created successfully at: {created}", written);
        Assert.Equal($"The file {grown} has been updated (1 replacement).", edited);
        Assert.Equal("123456789", File.ReadAllText(created));
        Assert.Equal("abcdefghij\n", File.ReadAllText(grown));
        Assert.Equal(2, completed.Count);
        Assert.Equal([written, edited], completed.Select(done => (object?)done.Result));
        Assert.All(completed, done =>
        {
            Assert.Equal(ToolCallOutcome.Succeeded, done.Outcome);
            Assert.Null(done.Change);
        });
        Assert.Equal(0, budget.Outstanding);
    }

    [Fact]
    public async Task CallEvents_EditOfATargetAtTheByteCapReportsItsChange()
    {
        var budget = new DisplayReadBudget();
        var invoker = BudgetedInvoker(budget);
        var (_, completed) = Observe(invoker);
        string file = Path.Combine(_bashRoot, "at-cap.txt");
        // 16,384 ASCII lines of 64 bytes: exactly MaxBytes, before and after an edit of the same length. Together the two
        // texts are also exactly UnifiedDiff.MaxInputChars, so the diff is still shown.
        string Line(int i) => i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture) + new string('.', 58) + "\n";
        string before = string.Concat(Enumerable.Range(0, 16_384).Select(Line));
        Assert.Equal(budget.MaxBytes, before.Length);
        File.WriteAllText(file, before);

        var result = await invoker.InvokeAsync(EditContext(file, "00100.", "ABCDE."), CancellationToken.None);

        Assert.Equal($"The file {file} has been updated (1 replacement).", result);
        string after = before.Replace("00100.", "ABCDE.", StringComparison.Ordinal);
        var change = Assert.Single(completed).Change;
        Assert.Equal(new ToolFileChange(file, before, after), change);
        Assert.Equal(UnifiedDiff.MaxInputChars, change!.Before!.Length + change.After.Length);
        var diff = UnifiedDiff.Lines(change.Before, change.After);
        Assert.Equal("@@ -98,7 +98,7 @@", diff[0]);
        Assert.Equal(["-" + Line(100).TrimEnd('\n'), "+ABCDE" + Line(100)[5..].TrimEnd('\n')],
            diff.Where(line => line[0] is '-' or '+'));
        Assert.Equal(0, budget.Outstanding);
    }

    [Fact]
    public async Task CallEvents_BlockedDisplayReadsFillTheBudgetUntilTheirFifosOpen()
    {
        if (OperatingSystem.IsWindows()) return;
        var budget = new DisplayReadBudget(TimeSpan.FromMilliseconds(200), maxOutstanding: 2);
        var invoker = BudgetedInvoker(budget);
        var (_, completed) = Observe(invoker);
        // A Write that never opens its target, so a display read blocked opening a FIFO stays blocked.
        var write = new ToolFunction(WriteTool.Name, "w", """{"type":"object"}""", "write",
            (args, _) => Task.FromResult("wrote " + Path.GetFileName(ToolArgs.GetString(args, "file_path"))), ["file_path"]);
        FunctionInvocationContext WriteTo(string target) =>
            Context(write, "w-" + Path.GetFileName(target), new Dictionary<string, object?> { ["file_path"] = target });
        var fifos = new List<string>();
        foreach (string name in new[] { "p1.txt", "p2.txt", "p3.txt" })
        {
            fifos.Add(await TestFifo.CreateAsync(Path.Combine(_bashRoot, name)));
        }
        string small = Path.Combine(_bashRoot, "small.txt");
        File.WriteAllText(small, "a\nb\n");

        var blocked = new List<string>();
        try
        {
            // Blocked: each read times out and is abandoned, and still holds its slot; each call returns its own result.
            foreach (string fifo in fifos.Take(2))
            {
                var call = invoker.InvokeAsync(WriteTo(fifo), CancellationToken.None).AsTask();
                blocked.Add(fifo);
                Assert.Equal("wrote " + Path.GetFileName(fifo), await call.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            Assert.Equal(2, budget.Outstanding);

            // Full: no read starts, for a third FIFO or for a regular file, and neither call changes.
            Assert.Equal("wrote p3.txt", await invoker.InvokeAsync(WriteTo(fifos[2]), CancellationToken.None));
            Assert.Equal(2, budget.Outstanding);
            var edited = await invoker.InvokeAsync(EditContext(small, "b", "c"), CancellationToken.None);
            Assert.Equal($"The file {small} has been updated (1 replacement).", edited);
            Assert.Equal("a\nc\n", File.ReadAllText(small));
            Assert.Equal(2, budget.Outstanding);

            Assert.Equal(4, completed.Count);
            Assert.All(completed, done =>
            {
                Assert.True(done.Started);
                Assert.Equal(ToolCallOutcome.Succeeded, done.Outcome);
                Assert.Null(done.Change);
            });
        }
        finally
        {
            // Released: opening each blocked FIFO for writing lets its read finish.
            foreach (string fifo in blocked)
            {
                await TestFifo.ReleaseReaderAsync(fifo);
            }
        }
        await TestFifo.WaitForOutstandingAsync(budget, 0);

        await invoker.InvokeAsync(EditContext(small, "c", "d"), CancellationToken.None);
        Assert.Equal(new ToolFileChange(small, "a\nc\n", "a\nd\n"), completed[^1].Change);
    }

    [Fact]
    public async Task CallEvents_WriteOfANewFileReportsItsText()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);
        string file = Path.Combine(_bashRoot, "new.txt");

        await invoker.InvokeAsync(Context(WriteTool.Create(), "c1",
            new Dictionary<string, object?> { ["file_path"] = file, ["content"] = "l1\nl2\n" }), CancellationToken.None);

        Assert.Equal(new ToolFileChange(file, null, "l1\nl2\n"), Assert.Single(completed).Change);
    }

    [Fact]
    public async Task CallEvents_EditOfAnExistingFileReportsBothTexts()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);
        string file = Path.Combine(_bashRoot, "a.txt");
        File.WriteAllText(file, "a\nb\n");

        await invoker.InvokeAsync(Context(EditTool.Create(), "c1",
            new Dictionary<string, object?> { ["file_path"] = file, ["old_string"] = "b", ["new_string"] = "c" }), CancellationToken.None);

        Assert.Equal(new ToolFileChange(file, "a\nb\n", "a\nc\n"), Assert.Single(completed).Change);
    }

    [Fact]
    public async Task CallEvents_DeleteReportsTheRemovedText_AndAMissingFileReportsNoChange()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);
        string file = Path.Combine(_bashRoot, "a.txt");
        File.WriteAllText(file, "a\nb\n");

        await invoker.InvokeAsync(Context(DeleteTool.Create(), "c1", new Dictionary<string, object?> { ["file_path"] = file }),
            CancellationToken.None);
        await invoker.InvokeAsync(Context(DeleteTool.Create(), "c2", new Dictionary<string, object?> { ["file_path"] = file }),
            CancellationToken.None);

        Assert.False(File.Exists(file));
        Assert.Equal(new ToolFileChange(file, "a\nb\n", string.Empty), completed[0].Change);
        Assert.Equal(ToolCallOutcome.Failed, completed[1].Outcome);
        Assert.Null(completed[1].Change);
    }

    [Fact]
    public async Task CallEvents_DeleteOfASymlinkReportsNoChange()
    {
        if (OperatingSystem.IsWindows()) return;

        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);
        string target = Path.Combine(_bashRoot, "target.txt");
        File.WriteAllText(target, "keep\n");
        string link = Path.Combine(_bashRoot, "link.txt");
        File.CreateSymbolicLink(link, target);

        await invoker.InvokeAsync(Context(DeleteTool.Create(), "c1", new Dictionary<string, object?> { ["file_path"] = link }),
            CancellationToken.None);

        var done = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.Succeeded, done.Outcome);
        Assert.Null(done.Change);
        Assert.Equal("keep\n", File.ReadAllText(target));
    }

    [Fact]
    public async Task CallEvents_FailedEditReportsNoChange()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);
        string file = Path.Combine(_bashRoot, "a.txt");
        File.WriteAllText(file, "a\n");

        var result = await invoker.InvokeAsync(Context(EditTool.Create(), "c1",
            new Dictionary<string, object?> { ["file_path"] = file, ["old_string"] = "zzz", ["new_string"] = "c" }), CancellationToken.None);

        Assert.StartsWith("error: old_string not found", Assert.IsType<string>(result));
        var done = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.Failed, done.Outcome);
        Assert.True(done.Started);
        Assert.Null(done.Change);
    }

    [Fact]
    public async Task CallEvents_FailedReadAfterTheCallDropsOnlyTheChange()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);
        string file = Path.Combine(_bashRoot, "a.txt");
        File.WriteAllText(file, "a\n");
        // An Edit whose target is gone when the invoker reads it again.
        var edit = new ToolFunction(EditTool.Name, "e", """{"type":"object"}""", "write",
            (args, _) => { File.Delete(ToolArgs.GetString(args, "file_path")!); return Task.FromResult("ok"); }, ["file_path"]);

        var result = await invoker.InvokeAsync(Context(edit, "c1", new Dictionary<string, object?> { ["file_path"] = file }),
            CancellationToken.None);

        Assert.Equal("ok", result);
        var done = Assert.Single(completed);
        Assert.Equal(ToolCallOutcome.Succeeded, done.Outcome);
        Assert.Null(done.Change);
    }

    [Fact]
    public async Task CallEvents_ThrowingObserversLeaveTheCallUnchanged()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        invoker.CallStarted += _ => throw new InvalidOperationException("display broke");
        invoker.CallCompleted += _ => throw new InvalidOperationException("display broke");
        var (started, completed) = Observe(invoker);
        string file = Path.Combine(_bashRoot, "a.txt");

        var result = await invoker.InvokeAsync(Context(WriteTool.Create(), "c1",
            new Dictionary<string, object?> { ["file_path"] = file, ["content"] = "x" }), CancellationToken.None);

        Assert.Equal($"File created successfully at: {file}", result);
        Assert.Equal("x", File.ReadAllText(file));
        // A later observer still runs after a throwing one.
        Assert.Single(started);
        Assert.Equal(result, Assert.Single(completed).Result);
    }

    [Fact]
    public async Task CallEvents_CancelledWhileWaitingNeverStarts()
    {
        var write = new ToolFunction("Write", "w", """{"type":"object"}""", "write", (_, _) => Task.FromResult("ran"), ["file_path"]);
        var c0 = new FunctionCallContent("c0", "Write", new Dictionary<string, object?>());
        var c1 = new FunctionCallContent("c1", "Write", new Dictionary<string, object?>());
        var context = new FunctionInvocationContext
        {
            Function = write, Arguments = new AIFunctionArguments(), CallContent = c1,
            Messages = [new(ChatRole.Assistant, [c0, c1])], Options = new ChatOptions { Tools = [write] },
            FunctionCallIndex = 1, FunctionCount = 2
        };
        var invoker = CreateInvoker();
        var (started, completed) = Observe(invoker);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Equal("error: cancelled", await invoker.InvokeAsync(context, cts.Token));
        Assert.Empty(started);
        var done = Assert.Single(completed);
        Assert.False(done.Started);
        Assert.Equal(ToolCallOutcome.Failed, done.Outcome);
        Assert.Equal("error: cancelled", done.Result);
    }

    [Fact]
    public async Task CallEvents_CompletionIsReportedAfterInvocationCompletedWithTheFinalResult()
    {
        var order = new List<string>();
        var function = new ToolFunction("Observed", "d", EmptyObjectSchema, "read", (_, _) => Task.FromResult("ok"),
            invocationCompleted: (_, _) => { order.Add("tool"); throw new InvalidOperationException("completion\nfailed"); });
        var invoker = CreateInvoker();
        invoker.CallCompleted += _ => order.Add("report");
        var (_, completed) = Observe(invoker);

        Assert.Equal("error: completion failed", await invoker.InvokeAsync(Context(function, "c1"), CancellationToken.None));

        Assert.Equal(["tool", "report"], order);
        var done = Assert.Single(completed);
        Assert.True(done.Started);
        Assert.Equal(ToolCallOutcome.Failed, done.Outcome);
        Assert.Equal("error: completion failed", done.Result);
    }

    [Fact]
    public async Task CallEvents_BashNonZeroExitSucceeds()
    {
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit });
        var (_, completed) = Observe(invoker);

        var result = await invoker.InvokeAsync(Context(new BashTool(_bashRoot, null).Create(), "c1",
            new Dictionary<string, object?> { ["command"] = "exit 3" }), CancellationToken.None);

        Assert.Equal("exit code: 3", result);
        Assert.Equal(ToolCallOutcome.Succeeded, Assert.Single(completed).Outcome);
    }

    // ---- Loop limit (Story 13.1) ----

    private const string ProbeSchema = """{"type":"object","properties":{"path":{"type":"string"}}}""";

    private static readonly string StoppedAfter3 =
        "tool call blocked: this exact call (same tool, same arguments) already ran 3 times in a row with no change, so it was not run again. Try a different approach.";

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

    private static Dictionary<string, object?> JsonArgs(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
    }

    private async Task<object?> InvokeOne(ToolInvoker invoker, AIFunction function, IDictionary<string, object?> args) =>
        await invoker.InvokeAsync(Batch(function, args)[0], CancellationToken.None);

    private static string[] LoopLines(string logPath) => File.Exists(logPath)
        ? File.ReadAllLines(logPath).Where(line => JsonDocument.Parse(line).RootElement.GetProperty("kind").GetString() == "loop").ToArray()
        : [];

    [Fact]
    public async Task LoopLimit_FourthIdenticalCall_IsStopped_WithoutValidationGateHooksOrTool_AndLogsLoop()
    {
        int runs = 0, completions = 0;
        var probe = new ToolFunction("Probe", "d", ProbeSchema, "read", (_, _) => { runs++; return Task.FromResult("ok"); },
            invocationCompleted: (_, _) => completions++);
        var mock = new MockHookProcessExecutor();
        var hooks = new HookRunner(new HookSettings(PreToolUse: [new("Probe", [new(Command: "pre")])],
            PostToolUse: [new("Probe", [new(Command: "post")])]), mock);
        var diagnostics = new DiagnosticsLog(_sessionFolder, "sess-1");
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit },
            hooks, diagnostics: diagnostics);
        invoker.SetLoopLimit(3, "p");
        var (started, completed) = Observe(invoker);

        var results = new List<object?>();
        for (int i = 0; i < 5; i++) results.Add(await InvokeOne(invoker, probe, PathArgs("a.txt")));

        Assert.Equal(["ok", "ok", "ok", StoppedAfter3, StoppedAfter3], results);
        Assert.Equal(3, runs);
        Assert.Equal(6, mock.Invocations.Count);
        Assert.Equal(5, completions);
        Assert.Equal(3, started.Count);
        Assert.All(completed.Skip(3), call =>
        {
            Assert.False(call.Started);
            Assert.Equal(ToolCallOutcome.StoppedRepeated, call.Outcome);
            Assert.Equal("repeated 3 times", call.Reason);
            Assert.Equal(StoppedAfter3, call.Result);
            Assert.Equal("a.txt", call.Arguments["path"]?.ToString());
        });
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
    public async Task LoopLimit_StoppedCall_DoesNotRunValidation_EvenForInvalidArguments()
    {
        int runs = 0;
        var probe = new ToolFunction("Probe", "d", EmptyObjectSchema, "read", (_, _) => { runs++; return Task.FromResult("ok"); });
        var invoker = CreateInvoker();
        invoker.SetLoopLimit(1, "p");

        Assert.StartsWith("error: invalid arguments for Probe:", (string)(await InvokeOne(invoker, probe, PathArgs("x")))!);
        Assert.Equal(StoppedAfter3.Replace("ran 3 times", "ran 1 times"), await InvokeOne(invoker, probe, PathArgs("x")));
        Assert.Equal(0, runs);
    }

    [Fact]
    public async Task LoopLimit_SameMessageBatch_IsDecidedInCallOrder_WhateverTheExecutionOrder()
    {
        var ran = new List<int>();
        var probe = new ToolFunction("Probe", "d", ProbeSchema, "read", (args, _) =>
        {
            lock (ran) ran.Add(int.Parse(ToolArgs.GetString(args, "path")![1..]));
            return Task.FromResult("ok");
        });
        var invoker = CreateInvoker();
        invoker.SetLoopLimit(3, "p");
        // The model's arguments decide identity; the run-time arguments below only say which call ran.
        var contexts = Batch(probe, PathArgs("a"), PathArgs("a"), PathArgs("a"), PathArgs("a"));
        for (int i = 0; i < contexts.Length; i++) contexts[i].Arguments = new AIFunctionArguments(PathArgs("a" + i));

        var results = new object?[4];
        foreach (int i in new[] { 3, 1, 0, 2 }) results[i] = await invoker.InvokeAsync(contexts[i], CancellationToken.None);

        Assert.Equal(["ok", "ok", "ok", StoppedAfter3], results);
        Assert.Equal([1, 0, 2], ran);
    }

    [Fact]
    public async Task LoopLimit_ConcurrentBatch_StopsOnlyTheLastIndex()
    {
        var probe = new ToolFunction("Probe", "d", ProbeSchema, "read", async (_, _) => { await Task.Yield(); return "ok"; });
        var invoker = CreateInvoker();
        invoker.SetLoopLimit(3, "p");
        var contexts = Batch(probe, PathArgs("a"), PathArgs("a"), PathArgs("a"), PathArgs("a"));

        var results = await Task.WhenAll(contexts.Reverse().Select(c => Task.Run(() => invoker.InvokeAsync(c, CancellationToken.None).AsTask())));

        Assert.Equal(["ok", "ok", "ok", StoppedAfter3], results.Reverse());
    }

    [Fact]
    public async Task LoopLimit_ArgumentsAreComparedAsCanonicalJson_AndTheToolNameOrdinally()
    {
        var probe = new ToolFunction("Probe", "d", EmptyObjectSchema.Replace("false", "true"), "read", (_, _) => Task.FromResult("ok"));
        var lower = new ToolFunction("probe", "d", EmptyObjectSchema.Replace("false", "true"), "read", (_, _) => Task.FromResult("ok"));
        var invoker = CreateInvoker();
        invoker.SetLoopLimit(1, "p");

        Assert.Equal("ok", await InvokeOne(invoker, probe, JsonArgs("""{"a":1,"b":{"x":[{"m":1,"n":2}],"y":2}}""")));
        Assert.Equal(StoppedAfter3.Replace("ran 3 times", "ran 1 times"),
            await InvokeOne(invoker, probe, JsonArgs("""{ "b" : { "y":2, "x":[ {"n":2,"m":1} ] }, "a" : 1 }""")));
        // A different value, nested key or tool name case is another call.
        Assert.Equal("ok", await InvokeOne(invoker, probe, JsonArgs("""{"a":1,"b":{"x":[{"m":1,"n":3}],"y":2}}""")));
        Assert.Equal("ok", await InvokeOne(invoker, lower, JsonArgs("""{"a":1,"b":{"x":[{"m":1,"n":3}],"y":2}}""")));
        // Array order matters.
        Assert.Equal("ok", await InvokeOne(invoker, lower, JsonArgs("""{"a":[1,2]}""")));
        Assert.Equal("ok", await InvokeOne(invoker, lower, JsonArgs("""{"a":[2,1]}""")));
    }

    [Fact]
    public async Task LoopLimit_NullOrUnset_NeverStops()
    {
        var probe = new ToolFunction("Probe", "d", ProbeSchema, "read", (_, _) => Task.FromResult("ok"));
        var unset = CreateInvoker();
        var cleared = CreateInvoker();
        cleared.SetLoopLimit(1, "p");
        cleared.SetLoopLimit(null, "q");

        Assert.Null(unset.LoopLimit);
        Assert.Null(cleared.LoopLimit);
        for (int i = 0; i < 6; i++)
        {
            Assert.Equal("ok", await InvokeOne(unset, probe, PathArgs("a")));
            Assert.Equal("ok", await InvokeOne(cleared, probe, PathArgs("a")));
        }
        Assert.Equal(["ok", "ok", "ok", "ok", "ok"],
            await Task.WhenAll(Batch(probe, PathArgs("a"), PathArgs("a"), PathArgs("a"), PathArgs("a"), PathArgs("a"))
                .Select(c => unset.InvokeAsync(c, CancellationToken.None).AsTask())));
    }

    [Fact]
    public async Task LoopLimit_ADifferentCallInBetween_StartsANewRun_InRoundsAndInOneMessage()
    {
        var probe = new ToolFunction("Probe", "d", ProbeSchema, "read", (_, _) => Task.FromResult("ok"));
        var invoker = CreateInvoker();
        invoker.SetLoopLimit(3, "p");

        foreach (string path in new[] { "test", "test", "test", "edit", "test" })
        {
            Assert.Equal("ok", await InvokeOne(invoker, probe, PathArgs(path)));
        }
        Assert.Equal("ok", await InvokeOne(invoker, probe, PathArgs("test")));
        Assert.Equal("ok", await InvokeOne(invoker, probe, PathArgs("test")));
        Assert.Equal(StoppedAfter3, await InvokeOne(invoker, probe, PathArgs("test")));

        invoker.ResetRepeats();
        var contexts = Batch(probe, PathArgs("x"), PathArgs("x"), PathArgs("x"), PathArgs("y"), PathArgs("x"), PathArgs("x"));
        var results = await Task.WhenAll(contexts.Select(c => invoker.InvokeAsync(c, CancellationToken.None).AsTask()));
        Assert.All(results, result => Assert.Equal("ok", result));
    }

    [Fact]
    public async Task LoopLimit_Reset_StartsANewRun_AndANewLimitAppliesToTheNextDecision()
    {
        var probe = new ToolFunction("Probe", "d", ProbeSchema, "read", (_, _) => Task.FromResult("ok"));
        var diagnostics = new DiagnosticsLog(_sessionFolder, "sess-1");
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), diagnostics: diagnostics);
        invoker.SetLoopLimit(3, "p");
        for (int i = 0; i < 3; i++) Assert.Equal("ok", await InvokeOne(invoker, probe, PathArgs("a")));

        invoker.ResetRepeats();
        for (int i = 0; i < 3; i++) Assert.Equal("ok", await InvokeOne(invoker, probe, PathArgs("a")));
        Assert.Equal(StoppedAfter3, await InvokeOne(invoker, probe, PathArgs("a")));

        // The run continues across a limit change: the 5th identical call is over the new limit 2.
        invoker.SetLoopLimit(2, "q");
        Assert.Equal(2, invoker.LoopLimit);
        Assert.Equal(StoppedAfter3.Replace("ran 3 times", "ran 2 times"), await InvokeOne(invoker, probe, PathArgs("a")));
        var last = JsonDocument.Parse(LoopLines(diagnostics.FilePath)[^1]).RootElement;
        Assert.Equal(5, last.GetProperty("count").GetInt32());
        Assert.Equal(2, last.GetProperty("limit").GetInt32());
        Assert.Equal("q", last.GetProperty("profile").GetString());
    }

    [Fact]
    public async Task LoopLimit_StoppedWriteCall_WaitsForItsTurn_AndIdentityUsesTheModelsArgumentsBeforeUpdatedInput()
    {
        var order = new List<string>();
        int index = 0;
        var mock = new MockHookProcessExecutor
        {
            // Every PreToolUse rewrites the command differently; identity still uses the model's arguments.
            Handler = (_, _, _, _, _) => Task.FromResult(new HookProcessOutput(0,
                JsonSerializer.Serialize(new { hookSpecificOutput = new { updatedInput = new { command = $"run {Interlocked.Increment(ref index)}" } } }),
                "", false, TimeSpan.Zero))
        };
        var hooks = new HookRunner(new HookSettings(PreToolUse: [new("Bash", [new(Command: "rewrite")])]), mock);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bash = BashMock(async (args, _) =>
        {
            string command = ToolArgs.GetString(args, "command")!;
            if (command == "run 1") await release.Task;
            lock (order) order.Add(command);
            return "done";
        });
        var invoker = new ToolInvoker(_sessionFolder, "sess-1", new ToolSettings(), new ModeGate(_bashRoot) { Mode = AgentMode.Edit }, hooks);
        invoker.SetLoopLimit(1, "p");
        var (_, completed) = Observe(invoker);
        var contexts = Batch(bash, new Dictionary<string, object?> { ["command"] = "same" },
            new Dictionary<string, object?> { ["command"] = "same" });

        var second = invoker.InvokeAsync(contexts[1], CancellationToken.None).AsTask();
        var first = invoker.InvokeAsync(contexts[0], CancellationToken.None).AsTask();
        await Task.Delay(100);
        Assert.False(second.IsCompleted);
        release.SetResult();

        Assert.Equal("done", await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(StoppedAfter3.Replace("ran 3 times", "ran 1 times"), await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["run 1"], order);
        Assert.Equal([ToolCallOutcome.Succeeded, ToolCallOutcome.StoppedRepeated], completed.Select(c => c.Outcome));
    }
}
