using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Cli;

public sealed class JsonLinesOutputTests
{
    private readonly StringWriter _stdout = new();

    private JsonElement[] Lines() => Lines(_stdout);

    private static JsonElement[] Lines(StringWriter writer) => writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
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
    public void NothingIsWrittenBeforeStart_AndTheFirstResultOrErrorEndsTheStream()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Assistant("early", null);
        output.Usage(new ProviderCallRecord("m", "ok", null, 1, 0, 1, null));
        output.Result("too early");
        output.Error("too early", canceled: false);
        Assert.Empty(_stdout.ToString());

        output.Start("s", "p", AgentMode.Ask);
        output.Result("answer");
        output.Error("late", canceled: true);
        output.Assistant("late", null);
        Assert.Equal(["start", "result"], Types(Lines()));
        Assert.Equal("answer", Lines()[1].GetProperty("text").GetString());

        var errorStdout = new StringWriter();
        var errored = new JsonLinesOutput(errorStdout);
        errored.Start("s", "p", AgentMode.Ask);
        errored.Error("canceled", canceled: true);
        errored.Result("late");
        var lines = Lines(errorStdout);
        Assert.Equal(["start", "error"], Types(lines));
        Assert.True(lines[1].GetProperty("canceled").GetBoolean());
    }

    [Fact]
    public void QuestionEvents_CarryTheChildsIdTheCallTheQuestionTheSourceAndTheAnswer()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        output.QuestionAsked("s.1", "ask", "Which <port>?\nSay so.");
        output.QuestionResolved("s.1", "ask", "fork", "use 8080");
        output.QuestionResolved("s.2", "ask-2", "none", null);

        var lines = Lines();
        Assert.Equal("""{"type":"questionAsked","agentId":"s.1","callId":"ask","question":"Which <port>?\nSay so."}""",
            _stdout.ToString().Split('\n')[1]);
        Assert.Equal(["start", "questionAsked", "questionResolved", "questionResolved"], Types(lines));
        Assert.Equal("""{"type":"questionResolved","agentId":"s.1","callId":"ask","source":"fork","answer":"use 8080"}""", lines[2].GetRawText());
        Assert.Equal("none", lines[3].GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, lines[3].GetProperty("answer").ValueKind);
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

    [Theory]
    [InlineData("turn", 1, true)] // the second Ctrl+C of a running turn
    [InlineData("idle", 1, true)] // no turn to cancel
    [InlineData("result", 0, false)]
    [InlineData("error", 1, false)]
    public void OneShotTerminal_Jsonl_CtrlC_ExitsWithTheRunsCode_AndWritesTheCanceledErrorOnlyOnAnOpenStream(string state,
        int code, bool writesError)
    {
        var output = new JsonLinesOutput(_stdout);
        int? exitCode = null;
        string? atExit = null;
        using var terminal = new OneShotTerminal(_stdout, new StringWriter(), onExit: c => (exitCode, atExit) = (c, _stdout.ToString()),
            jsonLines: output);
        output.Start("s", "p", AgentMode.Ask);
        using var cts = new CancellationTokenSource();
        using var registration = state == "turn" ? terminal.RegisterTurnCancellation(cts) : null;
        // The Repl writes the result or error straight to its stream, not through the terminal.
        if (state == "result") output.Result("done");
        if (state == "error") output.Error("failed", canceled: false);
        string before = _stdout.ToString();

        if (state == "turn")
        {
            terminal.HandleCancelKey();
            Assert.True(cts.IsCancellationRequested);
            Assert.Null(exitCode);
        }
        terminal.HandleCancelKey();

        Assert.Equal(code, exitCode);
        // Everything was written before the exit.
        Assert.Equal(_stdout.ToString(), atExit);
        if (writesError)
        {
            var lines = Lines();
            Assert.Equal(["start", "error"], Types(lines));
            Assert.True(lines[1].GetProperty("canceled").GetBoolean());
        }
        else
        {
            Assert.Equal(before, _stdout.ToString());
        }
    }

    private sealed class ThrowingOpaque
    {
        public override string ToString() => throw new InvalidOperationException("ToString must not be called");
    }

    [Fact]
    public void ToolCallCompletedAndCallNotExecuted_WithOpaqueArgs_EmitBothEventsPreservingValidSiblingsWithoutToString()
    {
        var output = new JsonLinesOutput(_stdout);
        output.Start("s", "p", AgentMode.Ask);
        var invalidArgs = new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["path"] = "keep.txt",
            ["bad"] = new ThrowingOpaque()
        });
        var context = Context("call_bad", "Probe", invalidArgs);

        output.ToolCallCompleted(Completed(context, started: false, ToolCallOutcome.Failed, "error: invalid arguments for Probe: bad"));
        output.CallNotExecuted(new FunctionCallContent("call_skipped", "Probe", new Dictionary<string, object?>
        {
            ["path"] = "other.txt",
            ["bad"] = new ThrowingOpaque()
        }));

        var lines = Lines();
        Assert.Equal(["start", "assistant", "toolCall", "toolResult", "toolCall", "toolResult"], Types(lines));

        Assert.Equal("call_bad", lines[2].GetProperty("id").GetString());
        Assert.Equal("Probe", lines[2].GetProperty("name").GetString());
        Assert.Equal("keep.txt", lines[2].GetProperty("input").GetProperty("path").GetString());
        Assert.Equal(typeof(ThrowingOpaque).FullName,
            lines[2].GetProperty("input").GetProperty("bad").GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());
        Assert.Equal("call_bad", lines[3].GetProperty("id").GetString());
        Assert.Equal("failed", lines[3].GetProperty("outcome").GetString());

        Assert.Equal("call_skipped", lines[4].GetProperty("id").GetString());
        Assert.Equal("other.txt", lines[4].GetProperty("input").GetProperty("path").GetString());
        Assert.Equal(typeof(ThrowingOpaque).FullName,
            lines[4].GetProperty("input").GetProperty("bad").GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());
        Assert.Equal("call_skipped", lines[5].GetProperty("id").GetString());
        Assert.Equal("notExecuted", lines[5].GetProperty("outcome").GetString());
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

    private sealed class ScriptedClient(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> stream) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => stream(cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static readonly Profile TestProfile = new(Model: "m", Endpoint: "https://example.com", ApiKey: "k");

    private static ChatResponseUpdate CallsUpdate(params string[] ids) => new()
    {
        Role = ChatRole.Assistant,
        Contents = ids.Select(id => (AIContent)new FunctionCallContent(id, "Read",
            new Dictionary<string, object?> { ["file_path"] = id + ".txt" })).ToList()
    };

    /// <summary>Runs one turn through <see cref="TurnLoop"/>, a jsonl <see cref="OneShotTerminal"/> and
    /// <see cref="JsonLinesOutput"/> on <paramref name="stdout"/>, closing the stream the way a canceled one-shot run does.</summary>
    private static async Task<TurnResult> RunCanceledTurnAsync(StringWriter stdout,
        Func<OneShotTerminal, JsonLinesOutput, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> stream)
    {
        var output = new JsonLinesOutput(stdout);
        using var terminal = new OneShotTerminal(stdout, new StringWriter(), onExit: _ => { }, jsonLines: output);
        output.Start("s", "p", AgentMode.Ask);
        var session = new CodeNinja.Session.Session("/tmp/repo", TestProfile);
        var result = await new TurnLoop(session, new ScriptedClient(ct => stream(terminal, output, ct)), terminal)
            .RunTurnAsync("Q", new ChatMessage(ChatRole.System, "prefix"));
        output.Error("Turn canceled.", canceled: true);
        return result;
    }

    [Fact]
    public async Task CanceledAfterSomeResults_WritesNotExecutedCallsAfterTheRanOnes_ThenTheCanceledError()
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

        var result = await RunCanceledTurnAsync(_stdout, Stream);

        Assert.True(result.IsCanceled);
        var lines = Lines();
        Assert.Equal(["start", "assistant", "toolCall", "toolResult", "toolCall", "toolResult", "error"], Types(lines));
        Assert.Equal("two reads", lines[1].GetProperty("text").GetString());
        Assert.Equal(["c1", "c1", "c2", "c2"], lines[2..6].Select(l => l.GetProperty("id").GetString()));
        Assert.Equal("succeeded", lines[3].GetProperty("outcome").GetString());
        Assert.Equal("c2.txt", lines[4].GetProperty("input").GetProperty("file_path").GetString());
        Assert.Equal("notExecuted", lines[5].GetProperty("outcome").GetString());
        Assert.True(lines[6].GetProperty("canceled").GetBoolean());

        // Canceled before any result: the discarded round writes no tool events.
        async IAsyncEnumerable<ChatResponseUpdate> Discarded(OneShotTerminal terminal, JsonLinesOutput output,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return CallsUpdate("c1", "c2");
            terminal.HandleCancelKey();
            ct.ThrowIfCancellationRequested();
        }

        var discardedStdout = new StringWriter();
        Assert.True((await RunCanceledTurnAsync(discardedStdout, Discarded)).IsCanceled);
        Assert.Equal(["start", "error"], Types(Lines(discardedStdout)));
    }
}
