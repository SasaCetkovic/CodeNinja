using System.Runtime.CompilerServices;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

/// <summary>
/// One turn through <see cref="TurnLoop"/>: streamed text and reasoning, what a failure or cancellation commits, the tool
/// loop through function invocation, hand-off after a round, and a discarded round.
/// </summary>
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

    /// <summary>
    /// A failed or canceled stream discards a partial assistant message; a round with some results is committed, the
    /// calls without one answered as not executed. The session stays usable for the next turn.
    /// </summary>
    [Theory]
    [InlineData("provider-failure", "user", false, false)]
    [InlineData("ctrl-c", "user", false, true)]
    [InlineData("fails-after-some-results", "user assistant tool", false, false)]
    [InlineData("fails-before-any-result", "user", false, false)]
    [InlineData("unanswered-calls", "user assistant tool", true, false)]
    public async Task RunTurnAsync_FailureOrCancellation_CommitsOnlyCompleteUnits(string scenario, string roles, bool success,
        bool canceled)
    {
        using var cts = new CancellationTokenSource();

        async IAsyncEnumerable<ChatResponseUpdate> Gen([EnumeratorCancellation] CancellationToken ct)
        {
            switch (scenario)
            {
                case "provider-failure":
                    yield return new ChatResponseUpdate { Contents = [new TextContent("Partial text")], Role = ChatRole.Assistant };
                    await Task.Yield();
                    throw new TurnFailureException("Stream interrupted by provider 500 error");
                case "ctrl-c":
                    yield return new ChatResponseUpdate { Contents = [new TextContent("First chunk")], Role = ChatRole.Assistant };
                    cts.Cancel(); // Simulate Ctrl+C during streaming
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(1000, ct);
                    break;
                case "fails-after-some-results":
                    yield return Calls("c1", "c2");
                    yield return Results("c1");
                    await Task.Yield();
                    throw new TurnFailureException("boom");
                case "fails-before-any-result":
                    yield return Calls("c1", "c2");
                    await Task.Yield();
                    throw new TurnFailureException("boom");
                default:
                    // e.g. FICC stops at MaximumIterationsPerRequest and returns the last calls unanswered.
                    yield return Calls("c1");
                    break;
            }
        }

        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        using var swErr = new StringWriter();
        var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: swErr);

        var result = await new TurnLoop(session, new ScriptedStreamChatClient(Gen), terminal).RunTurnAsync("Q", _dummyPrefix, cts.Token);

        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(canceled, result.IsCanceled);
        if (scenario is "provider-failure")
        {
            Assert.IsType<TurnFailureException>(result.Error);
            Assert.NotEmpty(swErr.ToString());
        }
        Assert.Equal(roles, string.Join(' ', session.Transcript.Select(m => m.Role.Value)));
        Assert.Equal("Q", session.Transcript[0].Text);
        if (roles.EndsWith("tool", StringComparison.Ordinal))
        {
            var results = session.Transcript[2].Contents.OfType<FunctionResultContent>().ToList();
            string[] calls = scenario == "unanswered-calls" ? ["c1"] : ["c1", "c2"];
            Assert.Equal(calls, results.Select(r => r.CallId));
            Assert.Equal("error: not executed", results[^1].Result);
            if (calls.Length == 2) Assert.Equal("result c1", results[0].Result);
        }

        var recovery = new ScriptedStreamChatClient(_ => new[]
        {
            new ChatResponseUpdate { Contents = [new TextContent("Recovered response")], Role = ChatRole.Assistant }
        }.ToAsyncEnumerable());
        int before = session.Transcript.Count;
        Assert.True((await new TurnLoop(session, recovery, terminal).RunTurnAsync("Second try", _dummyPrefix)).IsSuccess);
        Assert.Equal(before + 2, session.Transcript.Count);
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
        var readTool = new CodeNinja.Tools.ToolFunction("Read", "d", """{"type":"object","properties":{}}""", ToolAccess.Read,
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
        var client = FunctionInvocation.Wrap(model, settings, new CodeNinja.Tools.ToolInvoker("/tmp/cn-unused", "s", settings, new CodeNinja.Tools.DisplayReadBudget(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CodeNinja.Tools.ToolInvoker>.Instance));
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
        var readTool = new CodeNinja.Tools.ToolFunction("Read", "d", """{"type":"object","properties":{}}""", ToolAccess.Read,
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
        var client = FunctionInvocation.Wrap(model, settings, new CodeNinja.Tools.ToolInvoker("/tmp/cn-unused", "s", settings, new CodeNinja.Tools.DisplayReadBudget(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CodeNinja.Tools.ToolInvoker>.Instance));
        var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter());
        int asked = 0;
        var result = await new TurnLoop(session, client, terminal, [readTool], handOffAfterRound: () =>
        {
            asked++;
            return handOff;
        }).RunTurnAsync("Q", _dummyPrefix);
        return (result, requests, asked, session);
    }

    [Theory]
    [InlineData(true, true, 1, 1)]
    [InlineData(true, false, 2, 1)]
    [InlineData(false, true, 1, 0)] // a final answer never asks to hand off
    public async Task RunTurnAsync_HandOffAfterAnAnsweredRound_StopsBeforeTheNextRequest(bool firstRoundHasCalls, bool handOff,
        int expectedRequests, int expectedAsked)
    {
        var (result, requests, asked, session) = await RunWithHandOff(firstRoundHasCalls, handOff);

        Assert.Equal(expectedRequests, requests);
        Assert.Equal(expectedAsked, asked);
        Assert.Null(result.Error);
        Assert.False(result.IsCanceled);
        bool handedOff = firstRoundHasCalls && handOff;
        Assert.Equal(handedOff, result.IsHandedOff);
        Assert.Equal(!handedOff, result.IsSuccess);
        // The answered calls of the committed rounds, handed off or not.
        Assert.Equal(firstRoundHasCalls ? 1 : 0, result.ToolCalls);
        if (handedOff)
        {
            // The completed round stays committed: user, assistant with its call, the results.
            Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], session.Transcript.Select(m => m.Role));
            Assert.Same(session.Transcript[1], result.AssistantMessage);
            Assert.Equal("file body", session.Transcript[2].Contents.OfType<FunctionResultContent>().Single().Result);
        }
        else
        {
            Assert.Equal("The answer.", session.Transcript[^1].Text);
        }
    }

    /// <summary>Ctrl+C during a tool call through FICC, or after the stream already carried the canceled result.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunTurnAsync_CtrlCDuringToolThroughFicc_CommitsCanceledResult_TurnCanceled(bool throughFicc)
    {
        using var cts = new CancellationTokenSource();
        var toolStarted = new TaskCompletionSource();
        var waitingTool = new CodeNinja.Tools.ToolFunction("Wait", "d", """{"type":"object"}""", ToolAccess.Read, async (_, ct) =>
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

        async IAsyncEnumerable<ChatResponseUpdate> Streamed([EnumeratorCancellation] CancellationToken ct)
        {
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new FunctionCallContent("call_w", "Wait", new Dictionary<string, object?>())] };
            yield return new ChatResponseUpdate { Role = ChatRole.Tool, Contents = [new FunctionResultContent("call_w", "error: canceled")] };
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        string folder = Path.Combine(Path.GetTempPath(), "cn-cancel-" + Guid.NewGuid().ToString("N"));
        var settings = new ToolSettings();
        IChatClient client = throughFicc
            ? FunctionInvocation.Wrap(model, settings, new CodeNinja.Tools.ToolInvoker(folder, "s", settings, new CodeNinja.Tools.DisplayReadBudget(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CodeNinja.Tools.ToolInvoker>.Instance))
            : new ScriptedStreamChatClient(Streamed);
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: new StringWriter());

        _ = toolStarted.Task.ContinueWith(_ => cts.CancelAfter(50));
        var result = await new TurnLoop(session, client, terminal, [waitingTool]).RunTurnAsync("Q", _dummyPrefix, cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(result.IsCanceled);
        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], session.Transcript.Select(m => m.Role));
        var frc = session.Transcript[2].Contents.OfType<FunctionResultContent>().Single();
        Assert.Equal("call_w", frc.CallId);
        Assert.Equal("error: canceled", frc.Result);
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
        int retry = output.IndexOf("unknown tool 'Foo'", StringComparison.Ordinal);
        int done = output.IndexOf("done", StringComparison.Ordinal);
        Assert.True(partial >= 0 && retry > partial && done > retry, output);
    }
}
