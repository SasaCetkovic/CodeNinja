using System.Runtime.CompilerServices;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Session;

public class TurnLoopTests
{
    private readonly Profile _dummyProfile = new(
        ModelId: "test-model",
        Provider: new ProviderSettings("https://example.com", "key"),
        Protocol: "chat-completions",
        PromptVariant: "glm"
    );

    private readonly ChatMessage _dummyPrefix = new(ChatRole.System, "System prompt prefix");

    private class ScriptedStreamChatClient : IChatClient
    {
        private readonly Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> _generator;

        public ChatClientMetadata Metadata { get; } = new("scripted", new Uri("https://example.com"), "scripted-model");

        public ScriptedStreamChatClient(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> generator)
        {
            _generator = generator;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return _generator(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [Fact]
    public async Task RunTurnAsync_StreamTextAnswer_RendersToTerminalAndCommitsUnits()
    {
        // Scenario 1: Stream text answer
        var updates = new[]
        {
            new ChatResponseUpdate { Contents = [new TextContent("Hello, ")], Role = ChatRole.Assistant },
            new ChatResponseUpdate { Contents = [new TextContent("world!")], Role = ChatRole.Assistant }
        };

        var client = new ScriptedStreamChatClient(ct => updates.ToAsyncEnumerable());
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr);

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Say hello", _dummyPrefix);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.AssistantMessage);
        Assert.Equal("Hello, world!", result.AssistantMessage.Text);

        // Terminal received streamed text
        string output = swOut.ToString();
        Assert.Contains("Hello, world!", output);

        // Session transcript holds user message and assistant message
        Assert.Equal(2, session.Transcript.Count);
        Assert.Equal("Say hello", session.Transcript[0].Text);
        Assert.Equal("Hello, world!", session.Transcript[1].Text);
    }

    [Fact]
    public async Task RunTurnAsync_StreamReasoningContent_WhenReasoningOn_DimmedAndCollapsed()
    {
        // Scenario 2: Reasoning ON
        var updates = new[]
        {
            new ChatResponseUpdate { Contents = [new TextReasoningContent("Thinking about code...")], Role = ChatRole.Assistant },
            new ChatResponseUpdate { Contents = [new TextContent("42")], Role = ChatRole.Assistant }
        };

        var client = new ScriptedStreamChatClient(ct => updates.ToAsyncEnumerable());
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr)
        {
            ReasoningVisible = true
        };

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Compute meaning", _dummyPrefix);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.AssistantMessage);

        var reasoningContent = result.AssistantMessage.Contents.OfType<TextReasoningContent>().FirstOrDefault();
        Assert.NotNull(reasoningContent);
        Assert.Equal("Thinking about code...", reasoningContent.Text);

        string output = swOut.ToString();
        // Dimmed reasoning
        Assert.Contains("\u001b[2mThinking about code...\u001b[0m", output);
        // Collapsed reasoning
        Assert.Contains("thought for", output);
        // Answer text
        Assert.Contains("42", output);
    }

    [Fact]
    public async Task RunTurnAsync_StreamReasoningContent_WhenReasoningOff_PreservedInTranscriptNotPrinted()
    {
        // Scenario 3: Reasoning OFF
        var updates = new[]
        {
            new ChatResponseUpdate { Contents = [new TextReasoningContent("Secret internal chain of thought")], Role = ChatRole.Assistant },
            new ChatResponseUpdate { Contents = [new TextContent("Visible result")], Role = ChatRole.Assistant }
        };

        var client = new ScriptedStreamChatClient(ct => updates.ToAsyncEnumerable());
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr)
        {
            ReasoningVisible = false
        };

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Do task", _dummyPrefix);

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.AssistantMessage);

        // Reasoning is still preserved on the assistant ChatMessage and transcript (AC, AD-3)
        var reasoningContent = result.AssistantMessage.Contents.OfType<TextReasoningContent>().FirstOrDefault();
        Assert.NotNull(reasoningContent);
        Assert.Equal("Secret internal chain of thought", reasoningContent.Text);

        // Terminal output must NOT contain reasoning or thought collapse
        string output = swOut.ToString();
        Assert.DoesNotContain("Secret internal chain of thought", output);
        Assert.DoesNotContain("thought for", output);
        Assert.Contains("Visible result", output);
    }

    [Fact]
    public async Task RunTurnAsync_ProviderFailure_DiscardsPartialAssistant_SessionUsable()
    {
        // Scenario 10: Provider failure mid-stream
        async IAsyncEnumerable<ChatResponseUpdate> FaultyGenerator([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new ChatResponseUpdate { Contents = [new TextContent("Partial text")], Role = ChatRole.Assistant };
            await Task.Yield();
            throw new TurnFailureException("Stream interrupted by provider 500 error");
        }

        var client = new ScriptedStreamChatClient(FaultyGenerator);
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr);

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Question causing error", _dummyPrefix);

        Assert.False(result.IsSuccess);
        Assert.False(result.IsCancelled);
        Assert.IsType<TurnFailureException>(result.Error);

        // Error message written to stderr
        Assert.Contains("Stream interrupted by provider 500 error", swErr.ToString());

        // Partial assistant message discarded; only user message committed
        Assert.Single(session.Transcript);
        Assert.Equal(ChatRole.User, session.Transcript[0].Role);
        Assert.Equal("Question causing error", session.Transcript[0].Text);

        // Session stays usable: can run next turn successfully
        var recoveryClient = new ScriptedStreamChatClient(ct => new[]
        {
            new ChatResponseUpdate { Contents = [new TextContent("Recovered response")], Role = ChatRole.Assistant }
        }.ToAsyncEnumerable());

        var recoveryLoop = new TurnLoop(session, recoveryClient, terminal);
        var secondResult = await recoveryLoop.RunTurnAsync("Second try", _dummyPrefix);

        Assert.True(secondResult.IsSuccess);
        Assert.Equal(3, session.Transcript.Count); // User1, User2, Assistant2
    }

    [Fact]
    public async Task RunTurnAsync_CtrlCCancellation_DiscardsPartialAssistant_KeepsCompletedUnits()
    {
        // Scenario 11: Ctrl+C turn cancellation
        var cts = new CancellationTokenSource();

        async IAsyncEnumerable<ChatResponseUpdate> SlowGenerator([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new ChatResponseUpdate { Contents = [new TextContent("First chunk")], Role = ChatRole.Assistant };
            cts.Cancel(); // Simulate Ctrl+C during streaming
            ct.ThrowIfCancellationRequested();
            await Task.Delay(1000, ct);
        }

        var client = new ScriptedStreamChatClient(SlowGenerator);
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        using var swOut = new StringWriter();
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: swErr);

        var loop = new TurnLoop(session, client, terminal);
        var result = await loop.RunTurnAsync("Cancel me", _dummyPrefix, cts.Token);

        Assert.True(result.IsCancelled);
        Assert.False(result.IsSuccess);

        // Completed user message is kept, partial assistant message discarded
        Assert.Single(session.Transcript);
        Assert.Equal("Cancel me", session.Transcript[0].Text);
    }

    private static ChatResponseUpdate Calls(params string[] callIds) => new()
    {
        Role = ChatRole.Assistant,
        Contents = callIds.Select(id => (AIContent)new FunctionCallContent(id, "Read", new Dictionary<string, object?>())).ToList()
    };

    private static ChatResponseUpdate Results(params string[] callIds) => new()
    {
        Role = ChatRole.Tool,
        Contents = callIds.Select(id => (AIContent)new FunctionResultContent(id, $"result {id}")).ToList()
    };

    [Fact]
    public async Task RunTurnAsync_TwoRoundToolLoopThroughFicc_CommitsRoundBeforeNextRequest()
    {
        // AC: when round 2's request is issued, round 1's assistant message and its results are already committed.
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var readTool = new CodeNinja.Tools.ToolFunction("Read", "d", """{"type":"object","properties":{}}""", "read",
            (_, _) => Task.FromResult("file body"));

        int transcriptCountAtRequest2 = -1;
        var model = new CodeNinja.Tests.Contracts.ScriptedChatClient();
        int request = 0;
        model.OnGetStreamingResponse = (_, _) =>
        {
            int req = Interlocked.Increment(ref request);
            if (req == 2)
            {
                transcriptCountAtRequest2 = session.Transcript.Count;
            }
            return Stream(req);
        };

        static async IAsyncEnumerable<ChatResponseUpdate> Stream(int req)
        {
            await Task.Yield();
            if (req == 1)
            {
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextReasoningContent("need to read")] };
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("call_1", "Read", new Dictionary<string, object?>())] };
            }
            else
            {
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("The answer.")] };
            }
        }

        var settings = new ToolSettings();
        var client = FunctionInvocation.Wrap(model, settings, new CodeNinja.Tools.ToolInvoker("/tmp/cn-unused", "s", settings));
        var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter());

        var result = await new TurnLoop(session, client, terminal, [readTool]).RunTurnAsync("Q", _dummyPrefix);

        Assert.True(result.IsSuccess, result.Error?.ToString());
        Assert.Equal(3, transcriptCountAtRequest2); // user, assistant(calls), tool(results)

        var transcript = session.Transcript;
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant], transcript.Select(m => m.Role));
        Assert.Equal("call_1", transcript[1].Contents.OfType<FunctionCallContent>().Single().CallId);
        Assert.Equal("need to read", transcript[1].Contents.OfType<TextReasoningContent>().Single().Text);
        var frc = transcript[2].Contents.OfType<FunctionResultContent>().Single();
        Assert.Equal("call_1", frc.CallId);
        Assert.Equal("file body", frc.Result);
        Assert.Equal("The answer.", transcript[3].Text);
        Assert.Empty(transcript[3].Contents.OfType<TextReasoningContent>()); // reasoning state reset per round

        // Exchange units: user, assistant+results, final assistant
        var units = session.ExchangeUnits;
        Assert.Equal(3, units.Count);
        Assert.Equal(2, units[1].Messages.Count);
    }

    /// <summary>FR28: a script through FICC with the hand-off predicate: its result, the requests, how often the predicate was asked.</summary>
    private async Task<(TurnResult Result, int Requests, int Asked, CodeNinja.Session.Session Session)> RunWithHandOff(
        bool firstRoundHasCalls, bool handOff)
    {
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var readTool = new CodeNinja.Tools.ToolFunction("Read", "d", """{"type":"object","properties":{}}""", "read",
            (_, _) => Task.FromResult("file body"));
        var model = new CodeNinja.Tests.Contracts.ScriptedChatClient();
        int requests = 0;
        model.OnGetStreamingResponse = (_, _) => Stream(Interlocked.Increment(ref requests), firstRoundHasCalls);

        static async IAsyncEnumerable<ChatResponseUpdate> Stream(int req, bool calls)
        {
            await Task.Yield();
            if (req == 1 && calls)
            {
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("Reading.")] };
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("call_1", "Read", new Dictionary<string, object?>())] };
            }
            else
            {
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("The answer.")] };
            }
        }

        var settings = new ToolSettings();
        var client = FunctionInvocation.Wrap(model, settings, new CodeNinja.Tools.ToolInvoker("/tmp/cn-unused", "s", settings));
        var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter());
        int asked = 0;
        var result = await new TurnLoop(session, client, terminal, [readTool], handOffAfterRound: () =>
        {
            asked++;
            return handOff;
        }).RunTurnAsync("Q", _dummyPrefix);
        return (result, requests, asked, session);
    }

    [Fact]
    public async Task RunTurnAsync_HandOffAfterAnAnsweredRound_StopsBeforeTheNextRequest()
    {
        var (result, requests, asked, session) = await RunWithHandOff(firstRoundHasCalls: true, handOff: true);

        Assert.True(result.IsHandedOff);
        Assert.False(result.IsSuccess);
        Assert.False(result.IsCancelled);
        Assert.Null(result.Error);
        Assert.Equal(1, requests);
        Assert.Equal(1, asked);
        // The completed round stays committed: user, assistant with its call, the results.
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], session.Transcript.Select(m => m.Role));
        Assert.Same(session.Transcript[1], result.AssistantMessage);
        Assert.Equal("file body", session.Transcript[2].Contents.OfType<FunctionResultContent>().Single().Result);
    }

    [Fact]
    public async Task RunTurnAsync_HandOffDeclined_ContinuesToTheAnswer()
    {
        var (result, requests, asked, session) = await RunWithHandOff(firstRoundHasCalls: true, handOff: false);

        Assert.True(result.IsSuccess);
        Assert.False(result.IsHandedOff);
        Assert.Equal(2, requests);
        Assert.Equal(1, asked);
        Assert.Equal("The answer.", session.Transcript[^1].Text);
    }

    [Fact]
    public async Task RunTurnAsync_AFinalAnswer_NeverAsksToHandOff()
    {
        var (result, requests, asked, _) = await RunWithHandOff(firstRoundHasCalls: false, handOff: true);

        Assert.True(result.IsSuccess);
        Assert.False(result.IsHandedOff);
        Assert.Equal(1, requests);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task RunTurnAsync_ToolsPassedAsChatOptions()
    {
        ChatOptions? seen = null;
        var model = new CodeNinja.Tests.Contracts.ScriptedChatClient
        {
            OnGetStreamingResponse = (_, o) => { seen = o; return new[] { new ChatResponseUpdate(ChatRole.Assistant, "ok") }.ToAsyncEnumerable(); }
        };
        var tool = new CodeNinja.Tools.ToolFunction("Read", "d", """{"type":"object"}""", "read", (_, _) => Task.FromResult(""));
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);

        await new TurnLoop(session, model, new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter()), [tool])
            .RunTurnAsync("Q", _dummyPrefix);

        Assert.NotNull(seen);
        Assert.Same(tool, Assert.Single(seen!.Tools!));
    }

    [Fact]
    public async Task RunTurnAsync_FailsAfterSomeResults_CommitsUnitWithNotExecutedForRest()
    {
        async IAsyncEnumerable<ChatResponseUpdate> Gen([EnumeratorCancellation] CancellationToken ct)
        {
            yield return Calls("c1", "c2");
            yield return Results("c1");
            await Task.Yield();
            throw new TurnFailureException("boom");
        }

        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var result = await new TurnLoop(session, new ScriptedStreamChatClient(Gen),
            new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter())).RunTurnAsync("Q", _dummyPrefix);

        Assert.False(result.IsSuccess);
        Assert.False(result.IsCancelled);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], session.Transcript.Select(m => m.Role));
        var results = session.Transcript[2].Contents.OfType<FunctionResultContent>().ToList();
        Assert.Equal(["c1", "c2"], results.Select(r => r.CallId));
        Assert.Equal("result c1", results[0].Result);
        Assert.Equal("error: not executed", results[1].Result);
    }

    [Fact]
    public async Task RunTurnAsync_FailsBeforeAnyResult_DiscardsAssistantMessage()
    {
        async IAsyncEnumerable<ChatResponseUpdate> Gen([EnumeratorCancellation] CancellationToken ct)
        {
            yield return Calls("c1", "c2");
            await Task.Yield();
            throw new TurnFailureException("boom");
        }

        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var result = await new TurnLoop(session, new ScriptedStreamChatClient(Gen),
            new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter())).RunTurnAsync("Q", _dummyPrefix);

        Assert.False(result.IsSuccess);
        Assert.Single(session.Transcript);
    }

    [Fact]
    public async Task RunTurnAsync_CancelledAfterResults_CommitsRoundThenReportsCancelled()
    {
        var cts = new CancellationTokenSource();

        async IAsyncEnumerable<ChatResponseUpdate> Gen([EnumeratorCancellation] CancellationToken ct)
        {
            yield return Calls("c1");
            yield return new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("c1", "error: cancelled")] };
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var result = await new TurnLoop(session, new ScriptedStreamChatClient(Gen),
            new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter())).RunTurnAsync("Q", _dummyPrefix, cts.Token);

        Assert.True(result.IsCancelled);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], session.Transcript.Select(m => m.Role));
        Assert.Equal("error: cancelled", session.Transcript[2].Contents.OfType<FunctionResultContent>().Single().Result);
    }

    [Fact]
    public async Task RunTurnAsync_CtrlCDuringToolThroughFicc_CommitsCancelledResult_TurnCancelled()
    {
        var cts = new CancellationTokenSource();
        var toolStarted = new TaskCompletionSource();
        var waitingTool = new CodeNinja.Tools.ToolFunction("Wait", "d", """{"type":"object"}""", "read", async (_, ct) =>
        {
            toolStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "never";
        });

        var model = new CodeNinja.Tests.Contracts.ScriptedChatClient();
        int request = 0;
        model.OnGetStreamingResponse = (_, _) => Stream(Interlocked.Increment(ref request));

        static async IAsyncEnumerable<ChatResponseUpdate> Stream(int req)
        {
            await Task.Yield();
            if (req == 1)
            {
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("call_w", "Wait", new Dictionary<string, object?>())] };
            }
            else
            {
                yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("should not be reached")] };
            }
        }

        string folder = Path.Combine(Path.GetTempPath(), "cn-cancel-" + Guid.NewGuid().ToString("N"));
        var settings = new ToolSettings();
        var client = FunctionInvocation.Wrap(model, settings, new CodeNinja.Tools.ToolInvoker(folder, "s", settings));
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter());

        _ = toolStarted.Task.ContinueWith(_ => cts.CancelAfter(50));
        var result = await new TurnLoop(session, client, terminal, [waitingTool]).RunTurnAsync("Q", _dummyPrefix, cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.IsCancelled);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], session.Transcript.Select(m => m.Role));
        var frc = session.Transcript[2].Contents.OfType<FunctionResultContent>().Single();
        Assert.Equal("call_w", frc.CallId);
        Assert.Equal("error: cancelled", frc.Result);
    }

    [Fact]
    public async Task RunTurnAsync_StreamEndsWithUnansweredCalls_CommitsWithNotExecuted()
    {
        // e.g. FICC stops at MaximumIterationsPerRequest and returns the last calls unanswered.
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var client = new ScriptedStreamChatClient(_ => new[] { Calls("c1") }.ToAsyncEnumerable());

        var result = await new TurnLoop(session, client,
            new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter())).RunTurnAsync("Q", _dummyPrefix);

        Assert.True(result.IsSuccess);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], session.Transcript.Select(m => m.Role));
        Assert.Equal("error: not executed", session.Transcript[2].Contents.OfType<FunctionResultContent>().Single().Result);
    }

    [Fact]
    public async Task RunTurnAsync_DiscardMarker_DropsRoundAndPrintsRetry()
    {
        var updates = new[]
        {
            new ChatResponseUpdate { Contents = [new TextReasoningContent("hmm")], Role = ChatRole.Assistant, MessageId = "m1" },
            new ChatResponseUpdate { Contents = [new TextContent("partial")], Role = ChatRole.Assistant, MessageId = "m1" },
            new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                MessageId = "m1",
                AdditionalProperties = new AdditionalPropertiesDictionary { ["cn.discard"] = "m1", ["cn.retryReason"] = "unknown tool 'Foo'" }
            },
            new ChatResponseUpdate { Contents = [new TextContent("done")], Role = ChatRole.Assistant, MessageId = "m2" }
        };

        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        using var swOut = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: swOut, errorWriter: new StringWriter());

        var result = await new TurnLoop(session, new ScriptedStreamChatClient(_ => updates.ToAsyncEnumerable()), terminal)
            .RunTurnAsync("Q", _dummyPrefix);

        Assert.True(result.IsSuccess);
        Assert.Equal([ChatRole.User, ChatRole.Assistant], session.Transcript.Select(m => m.Role));
        Assert.Equal("done", session.Transcript[1].Text);
        Assert.Equal("m2", session.Transcript[1].MessageId);
        Assert.Empty(session.Transcript[1].Contents.OfType<TextReasoningContent>());

        string output = swOut.ToString();
        int partial = output.IndexOf("partial", StringComparison.Ordinal);
        int retry = output.IndexOf("\n↻ retrying: unknown tool 'Foo'\n", StringComparison.Ordinal);
        int done = output.IndexOf("done", StringComparison.Ordinal);
        Assert.True(partial >= 0 && retry > partial && done > retry, output);
    }

    [Fact]
    public void ConsoleTerminal_DoubleCtrlC_ExitsWithCode1OnSecondCtrlC()
    {
        // Scenario 12: Double Ctrl+C
        int exitCodeCalled = -1;
        var terminal = new ConsoleTerminal(
            outWriter: new StringWriter(),
            errorWriter: new StringWriter(),
            onExit: code => exitCodeCalled = code);

        var cts = new CancellationTokenSource();
        using (terminal.RegisterTurnCancellation(cts))
        {
            // First Ctrl+C: cancels CTS, does not exit
            terminal.HandleCancelKey();
            Assert.True(cts.IsCancellationRequested);
            Assert.Equal(-1, exitCodeCalled);

            // Second Ctrl+C: exits with code 1 (AC)
            terminal.HandleCancelKey();
            Assert.Equal(1, exitCodeCalled);
        }
    }
}
