using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Cli;

public sealed class JsonLinesOutputTests
{
    private readonly StringWriter _stdout = new();

    private JsonElement[] Lines() => _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    private static string[] Types(JsonElement[] lines) => lines.Select(l => l.GetProperty("type").GetString()!).ToArray();

    private static FunctionInvocationContext Context(string callId, string name, AIFunctionArguments arguments)
    {
        var function = AIFunctionFactory.Create(() => "ok", name);
        return new FunctionInvocationContext
        {
            CallContent = new FunctionCallContent(callId, name, arguments),
            Function = function,
            Arguments = arguments
        };
    }

    private static ToolCallCompleted Completed(FunctionInvocationContext context, bool started, ToolCallOutcome outcome,
        string result) =>
        new(context, context.Function, context.Arguments, started, outcome, null, result, null);

    [Fact]
    public void NothingIsWrittenBeforeStart()
    {
        var output = new JsonLinesOutput(_stdout);

        output.Assistant("early", null);
        output.Usage(new ProviderCallRecord("m", "ok", null, 1, 0, 1, null));
        output.Result("too early");
        output.Error("too early", cancelled: false);

        Assert.Empty(_stdout.ToString());
    }

    [Fact]
    public void Handoff_NamesTheFileAndBothSessions()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Handoff(".agents/handoffs/early.md", "a", "b");
        output.Start("a", "p", AgentMode.Ask);

        output.Handoff(".agents/handoffs/20261005T120000Z-fix.md", "a", "b");
        output.Result("done");
        output.Handoff(".agents/handoffs/late.md", "b", "c");

        Assert.Equal(["start", "handoff", "result"], Types(Lines()));
        Assert.Equal("""{"type":"handoff","file":".agents/handoffs/20261005T120000Z-fix.md","from":"a","to":"b"}""",
            _stdout.ToString().Split('\n')[1]);
    }

    [Fact]
    public void StartCarriesSchemaVersionSessionProfileAndMode()
    {
        var output = new JsonLinesOutput(_stdout);

        output.Start("0199-session", "fireworks/kimi-k3", AgentMode.Plan);
        output.Start("again", "other", AgentMode.Edit);

        var start = Assert.Single(Lines());
        Assert.Equal("""{"type":"start","schemaVersion":1,"sessionId":"0199-session","profile":"fireworks/kimi-k3","mode":"plan"}""",
            _stdout.ToString().TrimEnd('\n'));
        Assert.Equal(1, start.GetProperty("schemaVersion").GetInt32());
    }

    [Fact]
    public void ResultClosesTheStream_LaterWritesAreDropped()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);

        output.Result("answer");
        output.Error("late", cancelled: true);
        output.Assistant("late", null);

        Assert.Equal(["start", "result"], Types(Lines()));
        Assert.Equal("answer", Lines()[1].GetProperty("text").GetString());
    }

    [Fact]
    public void ErrorClosesTheStream_WithMessageAndCancelled()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);

        output.Error("Turn cancelled.", cancelled: true);
        output.Result("late");

        var lines = Lines();
        Assert.Equal(["start", "error"], Types(lines));
        Assert.Equal("Turn cancelled.", lines[1].GetProperty("message").GetString());
        Assert.True(lines[1].GetProperty("cancelled").GetBoolean());
    }

    [Fact]
    public void StartedCall_WritesToolCallThenToolResult_RootEventsHaveNoAgentId()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        var arguments = new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["file_path"] = "/tmp/a.txt",
            ["limit"] = 5,
            ["json"] = JsonDocument.Parse("""{"nested":[1,"two"]}""").RootElement
        });
        var context = Context("call_1", "Read", arguments);

        output.ToolCallStarted(new ToolCallStarted(context, context.Function, arguments));
        output.ToolCallCompleted(Completed(context, started: true, ToolCallOutcome.Succeeded, "1\tline\n"));

        var lines = Lines();
        // The response that made the call gets its assistant event first.
        Assert.Equal(["start", "assistant", "toolCall", "toolResult"], Types(lines));
        Assert.Equal("call_1", lines[2].GetProperty("id").GetString());
        Assert.Equal("Read", lines[2].GetProperty("name").GetString());
        var input = lines[2].GetProperty("input");
        Assert.Equal("/tmp/a.txt", input.GetProperty("file_path").GetString());
        Assert.Equal(5, input.GetProperty("limit").GetInt32());
        Assert.Equal("two", input.GetProperty("json").GetProperty("nested")[1].GetString());
        Assert.Equal("call_1", lines[3].GetProperty("id").GetString());
        Assert.Equal("succeeded", lines[3].GetProperty("outcome").GetString());
        Assert.Equal("1\tline\n", lines[3].GetProperty("result").GetString());
        Assert.All(lines, line => Assert.False(line.TryGetProperty("agentId", out _)));
    }

    [Theory]
    [InlineData(ToolCallOutcome.BlockedByGate, "blockedByGate")]
    [InlineData(ToolCallOutcome.BlockedByHook, "blockedByHook")]
    [InlineData(ToolCallOutcome.StoppedRepeated, "stoppedRepeated")]
    [InlineData(ToolCallOutcome.Failed, "failed")]
    public void CallThatNeverStarted_StillWritesToolCallBeforeToolResult(ToolCallOutcome outcome, string expected)
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        var context = Context("call_w", "Write", new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "x" }));

        output.ToolCallCompleted(Completed(context, started: false, outcome, "tool call blocked: no"));

        var lines = Lines();
        Assert.Equal(["start", "assistant", "toolCall", "toolResult"], Types(lines));
        Assert.Equal("Write", lines[2].GetProperty("name").GetString());
        Assert.Equal("x", lines[2].GetProperty("input").GetProperty("file_path").GetString());
        Assert.Equal(expected, lines[3].GetProperty("outcome").GetString());
    }

    [Fact]
    public void EveryDefinedOutcome_WritesADocumentedName()
    {
        // docs/jsonl-output.md lists these; a new member needs an explicit case in OutcomeName and a doc entry.
        string[] documented = ["succeeded", "failed", "blockedByGate", "blockedByHook", "stoppedRepeated"];
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        var outcomes = Enum.GetValues<ToolCallOutcome>();
        foreach (var (outcome, i) in outcomes.Select((o, i) => (o, i)))
        {
            var context = Context($"call_{i}", "Read", new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "x" }));
            output.ToolCallCompleted(Completed(context, started: false, outcome, "r"));
        }

        var written = Lines().Where(l => l.GetProperty("type").GetString() == "toolResult")
            .Select(l => l.GetProperty("outcome").GetString()).ToArray();
        Assert.Equal(outcomes.Length, written.Length);
        Assert.All(written, name => Assert.Contains(name, documented));
    }

    [Fact]
    public void UnknownOutcome_WritesItsNameInsteadOfThrowing()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        var context = Context("call_u", "Read", new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "x" }));

        output.ToolCallCompleted(Completed(context, started: false, (ToolCallOutcome)99, "done"));

        var lines = Lines();
        Assert.Equal(["start", "assistant", "toolCall", "toolResult"], Types(lines));
        Assert.Equal("99", lines[3].GetProperty("outcome").GetString());
    }

    [Fact]
    public void RootToolEvent_WritesTheOpenResponseFirst_OncePerResponse()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        var first = Context("c1", "Read", new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "a" }));
        var second = Context("c2", "Read", new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "b" }));

        output.ResponseReasoning("think");
        output.ResponseText("let me ");
        output.ResponseText("look");
        output.ToolCallStarted(new ToolCallStarted(first, first.Function, first.Arguments!));
        output.ToolCallStarted(new ToolCallStarted(second, second.Function, second.Arguments!));
        output.ToolCallCompleted(Completed(first, started: true, ToolCallOutcome.Succeeded, "a"));
        output.ToolCallCompleted(Completed(second, started: true, ToolCallOutcome.Succeeded, "b"));
        output.Assistant("let me look", "think");
        output.ResponseText("done");
        output.Assistant("done", null);

        var lines = Lines();
        Assert.Equal(["start", "assistant", "toolCall", "toolCall", "toolResult", "toolResult", "assistant"], Types(lines));
        Assert.Equal("let me look", lines[1].GetProperty("text").GetString());
        Assert.Equal("think", lines[1].GetProperty("reasoning").GetString());
        Assert.Equal("done", lines[6].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, lines[6].GetProperty("reasoning").ValueKind);
    }

    [Fact]
    public void ChildToolEvent_LeavesTheRootResponseOpen()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("root", "p", AgentMode.Ask);
        var context = Context("c", "Glob", new AIFunctionArguments(new Dictionary<string, object?> { ["pattern"] = "*" }));

        output.ResponseText("root text");
        output.ToolCallStarted(new ToolCallStarted(context, context.Function, context.Arguments!), "root.1");
        output.Assistant("root text", null);

        var lines = Lines();
        Assert.Equal(["start", "toolCall", "assistant"], Types(lines));
        Assert.Equal("root text", lines[2].GetProperty("text").GetString());
    }

    [Fact]
    public void DiscardedAttempt_IsDroppedFromTheOpenResponse()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        var context = Context("c", "Read", new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "a" }));

        output.ResponseReasoning("bad reasoning");
        output.ResponseText("bad");
        output.ResponseDiscarded();
        output.ResponseText("good");
        output.ToolCallStarted(new ToolCallStarted(context, context.Function, context.Arguments!));

        var lines = Lines();
        Assert.Equal(["start", "assistant", "toolCall"], Types(lines));
        Assert.Equal("good", lines[1].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, lines[1].GetProperty("reasoning").ValueKind);
    }

    [Fact]
    public void ChildEvents_CarryAgentId()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("root", "p", AgentMode.Edit);
        var context = Context("c", "Glob", new AIFunctionArguments(new Dictionary<string, object?> { ["pattern"] = "*" }));

        output.SubagentStart("root.1", "spawn", "inspect", "child");
        output.ToolCallStarted(new ToolCallStarted(context, context.Function, context.Arguments!), "root.1");
        output.ToolCallCompleted(Completed(context, started: true, ToolCallOutcome.Succeeded, "a"), "root.1");
        output.Usage(new ProviderCallRecord("child-model", "ok", "stop", 10, 2, 3, null), "root.1");
        output.SubagentFinish("root.1", "completed", 1);

        var lines = Lines();
        Assert.Equal(["start", "subagentStart", "toolCall", "toolResult", "usage", "subagentFinish"], Types(lines));
        Assert.Equal("spawn", lines[1].GetProperty("parentCallId").GetString());
        Assert.Equal("inspect", lines[1].GetProperty("description").GetString());
        Assert.Equal("child", lines[1].GetProperty("profile").GetString());
        Assert.All(lines[1..], line => Assert.Equal("root.1", line.GetProperty("agentId").GetString()));
        Assert.Equal("completed", lines[5].GetProperty("outcome").GetString());
        Assert.Equal(1, lines[5].GetProperty("toolCalls").GetInt32());
    }

    [Fact]
    public void Usage_WritesEveryRecordField_NullsIncluded()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);

        output.Usage(new ProviderCallRecord("m", "error", null, null, null, null, null, "boom"));
        output.Usage(new ProviderCallRecord("m", "ok", "tool_calls", 5120, 4096, 40, 12));

        Assert.Equal(
            """{"type":"usage","model":"m","outcome":"error","finishReason":null,"inputTokens":null,"cachedInputTokens":null,"outputTokens":null,"reasoningTokens":null}""" + "\n" +
            """{"type":"usage","model":"m","outcome":"ok","finishReason":"tool_calls","inputTokens":5120,"cachedInputTokens":4096,"outputTokens":40,"reasoningTokens":12}""",
            string.Join('\n', _stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)));
    }

    [Fact]
    public void Assistant_WritesTextAndNullableReasoning_TextWithLineBreaksStaysOnOneLine()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);

        output.Assistant("", null);
        output.Assistant("two\nlines é", "thinking\r\n");

        var lines = Lines();
        Assert.Equal(3, lines.Length);
        Assert.Equal("", lines[1].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, lines[1].GetProperty("reasoning").ValueKind);
        Assert.Equal("two\nlines é", lines[2].GetProperty("text").GetString());
        Assert.Equal("thinking\r\n", lines[2].GetProperty("reasoning").GetString());
    }

    [Fact]
    public async Task ConcurrentWriters_NeverInterleaveLines()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        string big = new('x', 5000);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Task.Run(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                output.SubagentStart($"s.{n}", "spawn", big, "p");
            }
        })));

        var lines = Lines();
        Assert.Equal(1 + 8 * 50, lines.Length);
        Assert.All(lines[1..], line => Assert.Equal(big, line.GetProperty("description").GetString()));
    }

    [Fact]
    public void OneShotTerminal_Jsonl_DeliverFinalAnswerWritesResultEvenWhenEmpty_AndNoPlainText()
    {
        var output = new JsonLinesOutput(_stdout);
        using var terminal = new OneShotTerminal(_stdout, new StringWriter(), jsonLines: output);
        output.Start("s", "p", AgentMode.Ask);

        terminal.ResponseCompleted("", "why");
        terminal.DeliverFinalAnswer("");

        var lines = Lines();
        Assert.Equal(["start", "assistant", "result"], Types(lines));
        Assert.Equal("", lines[2].GetProperty("text").GetString());
    }

    [Fact]
    public void OneShotTerminal_Jsonl_SecondCtrlC_WritesErrorBeforeExiting()
    {
        var output = new JsonLinesOutput(_stdout);
        string? atExit = null;
        using var terminal = new OneShotTerminal(_stdout, new StringWriter(), onExit: _ => atExit = _stdout.ToString(),
            jsonLines: output);
        output.Start("s", "p", AgentMode.Ask);
        using var cts = new CancellationTokenSource();
        using var registration = terminal.RegisterTurnCancellation(cts);

        terminal.HandleCancelKey(null);
        terminal.HandleCancelKey(null);

        Assert.NotNull(atExit);
        var last = Lines()[^1];
        Assert.Equal("error", last.GetProperty("type").GetString());
        Assert.True(last.GetProperty("cancelled").GetBoolean());
        Assert.Equal("Exited on Ctrl+C.", last.GetProperty("message").GetString());
        Assert.Equal(_stdout.ToString(), atExit);
    }

    [Fact]
    public void OneShotTerminal_Jsonl_CtrlCAfterResult_ExitsWithZero_WritesNothing()
    {
        var output = new JsonLinesOutput(_stdout);
        int? exitCode = null;
        using var terminal = new OneShotTerminal(_stdout, new StringWriter(), onExit: code => exitCode = code,
            jsonLines: output);
        output.Start("s", "p", AgentMode.Ask);
        // The Repl writes result straight to its stream, not through the terminal.
        output.Result("done");
        string before = _stdout.ToString();

        terminal.HandleCancelKey(null);

        Assert.Equal(0, exitCode);
        Assert.Equal(before, _stdout.ToString());
        Assert.Equal(["start", "result"], Types(Lines()));
    }

    [Fact]
    public void OneShotTerminal_Jsonl_CtrlCAfterError_ExitsWithOne_WritesNothing()
    {
        var output = new JsonLinesOutput(_stdout);
        int? exitCode = null;
        using var terminal = new OneShotTerminal(_stdout, new StringWriter(), onExit: code => exitCode = code,
            jsonLines: output);
        output.Start("s", "p", AgentMode.Ask);
        output.Error("Turn failed.", cancelled: false);
        string before = _stdout.ToString();

        terminal.HandleCancelKey(null);

        Assert.Equal(1, exitCode);
        Assert.Equal(before, _stdout.ToString());
        var last = Lines()[^1];
        Assert.Equal("error", last.GetProperty("type").GetString());
        Assert.Equal("Turn failed.", last.GetProperty("message").GetString());
    }

    [Fact]
    public void OneShotTerminal_Jsonl_CtrlCBeforeOutcome_NoTurn_WritesErrorAndExitsWithOne()
    {
        var output = new JsonLinesOutput(_stdout);
        int? exitCode = null;
        using var terminal = new OneShotTerminal(_stdout, new StringWriter(), onExit: code => exitCode = code,
            jsonLines: output);
        output.Start("s", "p", AgentMode.Ask);

        terminal.HandleCancelKey(null);

        Assert.Equal(1, exitCode);
        Assert.False(output.ClosedByResult);
        var lines = Lines();
        Assert.Equal(["start", "error"], Types(lines));
        Assert.True(lines[1].GetProperty("cancelled").GetBoolean());
        Assert.Equal("Exited on Ctrl+C.", lines[1].GetProperty("message").GetString());
    }

    [Fact]
    public void OneShotTerminal_Jsonl_RejectedRepairAttempt_WritesNoAssistantForIt()
    {
        var output = new JsonLinesOutput(_stdout);
        using var terminal = new OneShotTerminal(_stdout, new StringWriter(), jsonLines: output);
        output.Start("s", "p", AgentMode.Ask);
        var context = Context("call_1", "Read", new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "a" }));

        terminal.Write("bad");
        terminal.WriteReasoningDelta("r");
        terminal.WriteRetry("x");
        terminal.Write("good");
        output.ToolCallStarted(new ToolCallStarted(context, context.Function, context.Arguments!));

        var lines = Lines();
        Assert.Equal(["start", "assistant", "toolCall"], Types(lines));
        Assert.Equal("good", lines[1].GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, lines[1].GetProperty("reasoning").ValueKind);
    }

    [Fact]
    public void ToolCallStarted_InputIsTheArgumentsTheCallRunsWith_NotTheModelsOriginal()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        var context = Context("call_1", "Read",
            new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "/original.txt" }));
        // A PreToolUse hook's updatedInput: the call runs with different arguments than the model sent.
        var updated = new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "/rewritten.txt", ["limit"] = 3 });

        output.ToolCallStarted(new ToolCallStarted(context, context.Function, updated));

        var input = Lines().Single(l => l.GetProperty("type").GetString() == "toolCall").GetProperty("input");
        Assert.Equal("/rewritten.txt", input.GetProperty("file_path").GetString());
        Assert.Equal(3, input.GetProperty("limit").GetInt32());
    }

    [Fact]
    public void CallNotExecuted_WritesToolCallThenNotExecutedResult_AfterTheOpenResponse()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        output.ResponseText("let me look");

        output.CallNotExecuted(new FunctionCallContent("call_1", "Read",
            new Dictionary<string, object?> { ["file_path"] = "/tmp/a.txt" }));
        output.CallNotExecuted(new FunctionCallContent("call_2", "Glob"));
        output.Assistant("let me look", null);

        var lines = Lines();
        Assert.Equal(["start", "assistant", "toolCall", "toolResult", "toolCall", "toolResult"], Types(lines));
        Assert.Equal("let me look", lines[1].GetProperty("text").GetString());
        Assert.Equal("call_1", lines[2].GetProperty("id").GetString());
        Assert.Equal("Read", lines[2].GetProperty("name").GetString());
        Assert.Equal("/tmp/a.txt", lines[2].GetProperty("input").GetProperty("file_path").GetString());
        Assert.Equal("call_1", lines[3].GetProperty("id").GetString());
        Assert.Equal("notExecuted", lines[3].GetProperty("outcome").GetString());
        Assert.Equal(TurnLoop.NotExecutedResult, lines[3].GetProperty("result").GetString());
        // A call without arguments has an empty input object.
        Assert.Equal("{}", lines[4].GetProperty("input").GetRawText());
        Assert.All(lines, line => Assert.False(line.TryGetProperty("agentId", out _)));
    }

    [Fact]
    public void ChildCallNotExecuted_CarriesAgentId_LeavesTheRootResponseOpen_DroppedAfterClose()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);

        output.CallNotExecuted(new FunctionCallContent("c1", "Read"), "s.1");
        output.ResponseText("root text");
        output.Assistant("root text", null);
        output.Result("done");
        output.CallNotExecuted(new FunctionCallContent("c2", "Read"), "s.1");

        var lines = Lines();
        Assert.Equal(["start", "toolCall", "toolResult", "assistant", "result"], Types(lines));
        Assert.Equal("s.1", lines[1].GetProperty("agentId").GetString());
        Assert.Equal("s.1", lines[2].GetProperty("agentId").GetString());
        // The child's events did not write the root response; it is written when it commits.
        Assert.Equal("root text", lines[3].GetProperty("text").GetString());
    }

    private sealed class ScriptedClient(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> stream) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => stream(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static readonly Profile TestProfile = new(ModelId: "m", Provider: new ProviderSettings("https://example.com", "k"));

    private static ChatResponseUpdate CallsUpdate(params string[] ids) => new()
    {
        Role = ChatRole.Assistant,
        Contents = ids.Select(id => (AIContent)new FunctionCallContent(id, "Read",
            new Dictionary<string, object?> { ["file_path"] = id + ".txt" })).ToList()
    };

    /// <summary>Runs one turn through <see cref="TurnLoop"/>, a jsonl <see cref="OneShotTerminal"/> and
    /// <see cref="JsonLinesOutput"/>, closing the stream the way a cancelled one-shot run does.</summary>
    private async Task<TurnResult> RunCancelledTurnAsync(
        Func<OneShotTerminal, JsonLinesOutput, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> stream)
    {
        var output = new JsonLinesOutput(_stdout);
        using var terminal = new OneShotTerminal(_stdout, new StringWriter(), onExit: _ => { }, jsonLines: output);
        output.Start("s", "p", AgentMode.Ask);
        var session = new CodeNinja.Session.Session("/tmp/repo", TestProfile);
        var result = await new TurnLoop(session, new ScriptedClient(ct => stream(terminal, output, ct)), terminal)
            .RunTurnAsync("Q", new ChatMessage(ChatRole.System, "prefix"));
        output.Error("Turn cancelled.", cancelled: true);
        return result;
    }

    [Fact]
    public async Task CancelledAfterSomeResults_WritesNotExecutedCallsAfterTheRanOnes_ThenTheCancelledError()
    {
        async IAsyncEnumerable<ChatResponseUpdate> Stream(OneShotTerminal terminal, JsonLinesOutput output,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("two reads")] };
            yield return CallsUpdate("c1", "c2");
            // c1 runs through the choke point, which reports it; then Ctrl+C before c2 runs.
            var context = Context("c1", "Read", new AIFunctionArguments(new Dictionary<string, object?> { ["file_path"] = "c1.txt" }));
            output.ToolCallStarted(new ToolCallStarted(context, context.Function, context.Arguments!));
            output.ToolCallCompleted(Completed(context, started: true, ToolCallOutcome.Succeeded, "1\tline\n"));
            yield return new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", "1\tline\n")] };
            terminal.HandleCancelKey();
            ct.ThrowIfCancellationRequested();
        }

        var result = await RunCancelledTurnAsync(Stream);

        Assert.True(result.IsCancelled);
        var lines = Lines();
        Assert.Equal(["start", "assistant", "toolCall", "toolResult", "toolCall", "toolResult", "error"], Types(lines));
        Assert.Equal("two reads", lines[1].GetProperty("text").GetString());
        Assert.Equal(["c1", "c1", "c2", "c2"], lines[2..6].Select(l => l.GetProperty("id").GetString()));
        Assert.Equal("succeeded", lines[3].GetProperty("outcome").GetString());
        Assert.Equal("c2.txt", lines[4].GetProperty("input").GetProperty("file_path").GetString());
        Assert.Equal("notExecuted", lines[5].GetProperty("outcome").GetString());
        Assert.Equal(TurnLoop.NotExecutedResult, lines[5].GetProperty("result").GetString());
        Assert.True(lines[6].GetProperty("cancelled").GetBoolean());
    }

    [Fact]
    public async Task CancelledBeforeAnyResult_WritesNoToolEventsForTheDiscardedRound()
    {
        async IAsyncEnumerable<ChatResponseUpdate> Stream(OneShotTerminal terminal, JsonLinesOutput output,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return CallsUpdate("c1", "c2");
            terminal.HandleCancelKey();
            ct.ThrowIfCancellationRequested();
        }

        var result = await RunCancelledTurnAsync(Stream);

        Assert.True(result.IsCancelled);
        Assert.Equal(["start", "error"], Types(Lines()));
    }

    [Fact]
    public void OneShotTerminal_TextMode_ResponseCompletedAndCallNotExecutedWriteNothing()
    {
        var stderr = new StringWriter();
        using var terminal = new OneShotTerminal(_stdout, stderr);

        terminal.ResponseCompleted("text", "reasoning");
        terminal.CallNotExecuted(new FunctionCallContent("c1", "Read"));

        Assert.Null(terminal.JsonLines);
        Assert.Empty(_stdout.ToString());
        Assert.Empty(stderr.ToString());
    }
}
