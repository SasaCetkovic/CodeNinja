using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Session;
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

        Assert.Equal("error: not available in ask mode", result);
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

        // Not in plan mode: not reported.
        gate.Mode = AgentMode.Edit;
        await invoker.InvokeAsync(Context(WriteTool.Create(), "c7", WriteArgs(plan)), CancellationToken.None);
        Assert.Equal(2, raised.Count);
    }
}
