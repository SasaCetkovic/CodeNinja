using System.Runtime.CompilerServices;
using CodeNinja.Cli;
using CodeNinja.Config;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Session;

/// <summary>
/// One turn through <see cref="TurnLoop"/>: streamed text and reasoning, what a failure or cancellation commits, the tool
/// loop through function invocation, hand-off after a round, and a discarded round.
/// </summary>
public class TurnLoopTests
{
    private readonly Profile _dummyProfile = new(
        Model: "test-model",
        Endpoint: "https://example.com", ApiKey: "key",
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

    private sealed class FailingCompletionTerminal(bool cancel) : ConsoleTerminal(outWriter: TextWriter.Null, errorWriter: TextWriter.Null), ITurnTerminal
    {
        public int Completions { get; private set; }

        void ITurnTerminal.ResponseCompleted(string text, string? reasoning)
        {
            if (++Completions != 1) return;
            if (cancel) throw new OperationCanceledException();
            throw new IOException("output failed");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureAfterCommittingAToolRound_DoesNotSaveItAgain(bool cancel)
    {
        var folder = Directory.CreateTempSubdirectory("cn-turn-commit-").FullName;
        try
        {
            var id = Guid.CreateVersion7().ToString();
            var hashes = PrefixHashes.Compute([], new PrefixParts("v", "i"));
            using var terminal = new FailingCompletionTerminal(cancel);
            using var client = new ScriptedStreamChatClient(_ => new[] { Calls("c1"), Results("c1") }.ToAsyncEnumerable());
            using (var store = SessionStore.Create(folder, id, () => new SessionHeader(id, folder, "p", hashes)))
            {
                var session = new CodeNinja.Session.Session(folder, _dummyProfile, id, store);
                var result = await new TurnLoop(session, client, terminal).RunTurnAsync("Q", _dummyPrefix);

                Assert.False(result.IsSuccess);
                Assert.Equal(cancel, result.IsCanceled);
                if (!cancel) Assert.IsType<IOException>(result.Error);
                Assert.Equal(1, terminal.Completions);
                Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool], session.Transcript.Select(m => m.Role));
            }

            // Use the strict reader: ordinary resume tolerates duplicate IDs in older histories.
            using var stream = File.OpenRead(SessionStore.PathFor(folder, id));
            var loaded = SessionStore.ReadIntactRoot(stream, id, null, CancellationToken.None);
            Assert.Equal(2, loaded.Units.Count);
            var messages = loaded.Units[1].Messages;
            Assert.Equal("c1", Assert.Single(messages[0].Contents.OfType<FunctionCallContent>()).CallId);
            Assert.Equal("c1", Assert.Single(messages[1].Contents.OfType<FunctionResultContent>()).CallId);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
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

    [Theory]
    [InlineData(null, 42)]
    [InlineData(2, 2)]
    public async Task ToolRounds_ContinuePastFortyByDefault_AndWarnOnceAtAnExplicitLimit(int? limit, int rounds)
    {
        var session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile);
        var tool = new CodeNinja.Tools.ToolFunction("Read", "d", """{"type":"object","properties":{}}""", ToolAccess.Read,
            (_, _) => Task.FromResult("file body"));
        var settings = new ToolSettings(MaxIterations: limit);
        var invoker = new CodeNinja.Tools.ToolInvoker("/tmp/cn-unused", "s", settings, new CodeNinja.Tools.DisplayReadBudget(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CodeNinja.Tools.ToolInvoker>.Instance);
        var errors = new StringWriter();
        using var terminal = new ConsoleTerminal(outWriter: new StringWriter(), errorWriter: errors);
        var model = new CodeNinja.Tests.Contracts.ScriptedChatClient();
        var request = 0;
        model.OnGetStreamingResponse = (_, options) =>
        {
            request++;
            if (request <= rounds)
            {
                Assert.NotEmpty(options!.Tools!);
                Assert.Empty(errors.ToString());
                return new[] { Calls($"a{request}", $"b{request}") }.ToAsyncEnumerable();
            }

            if (limit.HasValue)
            {
                Assert.True(options?.Tools is not { Count: > 0 } || options.ToolMode == ChatToolMode.None);
                Assert.StartsWith("warning: Tool round limit reached (tools.maxIterations = 2)", errors.ToString());
            }

            return new[] { new ChatResponseUpdate(ChatRole.Assistant, "done") }.ToAsyncEnumerable();
        };
        using var client = FunctionInvocation.Wrap(model, settings, invoker);
        var result = await new TurnLoop(session, client, terminal, [tool]).RunTurnAsync("Q", _dummyPrefix);

        Assert.True(result.IsSuccess, result.Error?.ToString());
        Assert.Equal(rounds * 2, result.ToolCalls);
        Assert.Equal("done", result.AssistantMessage!.Text);
        Assert.Equal(limit.HasValue ? 1 : 0, errors.ToString().Split('\n').Count(line => line.Contains("tools.maxIterations")));
    }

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

    private sealed class ThrowingOpaque
    {
        public override string ToString() => throw new InvalidOperationException("ToString must not be called");
    }

    /// <summary>
    /// End-to-end turn regression for the MEAI tool boundary: an opaque argument is strictly rejected (tool never runs),
    /// valid siblings and call IDs survive into persisted history and JSONL output via a deterministic placeholder without
    /// calling ToString(), the model receives the recoverable validation error on round 2 and completes the turn, and the
    /// persisted exchange reloads and replays cleanly.
    /// </summary>
    [Fact]
    public async Task RunTurnAsync_OpaqueToolCallArgument_RejectsExecutionPersistsExchangeEmitsJsonlAndContinuesTurn()
    {
        string folder = Directory.CreateTempSubdirectory("cn-turn-opaque-").FullName;
        try
        {
            var executedPaths = new List<string>();
            var probe = new CodeNinja.Tools.ToolFunction(
                "Probe",
                "Inspect a path",
                """{"type":"object","properties":{"path":{"type":"string"},"traceId":{"type":"string"}},"required":["path"]}""",
                ToolAccess.Read,
                (args, _) =>
                {
                    string path = CodeNinja.Tools.ToolArgs.GetString(args, "path") ?? "";
                    lock (executedPaths) executedPaths.Add(path);
                    return Task.FromResult("ok:" + path);
                });

            var traceId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
            var seenRound2Results = new List<(string CallId, string Text)>();
            var model = new CodeNinja.Tests.Contracts.ScriptedChatClient();
            int request = 0;
            model.OnGetStreamingResponse = (messages, _) =>
            {
                int req = Interlocked.Increment(ref request);
                if (req == 2)
                {
                    foreach (var result in messages.SelectMany(m => m.Contents.OfType<FunctionResultContent>()))
                    {
                        seenRound2Results.Add((result.CallId, result.Result?.ToString() ?? ""));
                    }
                }

                return Stream(req, traceId);
            };

            static async IAsyncEnumerable<ChatResponseUpdate> Stream(int req, Guid traceId)
            {
                await Task.Yield();
                if (req == 1)
                {
                    yield return new ChatResponseUpdate
                    {
                        Role = ChatRole.Assistant,
                        Contents =
                        [
                            new FunctionCallContent("call_bad", "Probe", new Dictionary<string, object?>
                            {
                                ["path"] = "blocked.txt",
                                ["opaque"] = new ThrowingOpaque(),
                                ["nested"] = new object?[] { "kept", new ThrowingOpaque() }
                            }),
                            new FunctionCallContent("call_ok", "Probe", new Dictionary<string, object?>
                            {
                                ["path"] = "ok.txt",
                                ["traceId"] = traceId
                            })
                        ]
                    };
                }
                else
                {
                    yield return new ChatResponseUpdate
                    {
                        Role = ChatRole.Assistant,
                        Contents = [new TextContent("Recovered after validation error.")]
                    };
                }
            }

            string sessionId = Guid.CreateVersion7().ToString();
            var hashes = PrefixHashes.Compute([], new PrefixParts("v", "i"));
            var settings = new ToolSettings();
            var invoker = new CodeNinja.Tools.ToolInvoker(
                folder,
                sessionId,
                settings,
                new CodeNinja.Tools.DisplayReadBudget(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CodeNinja.Tools.ToolInvoker>.Instance);

            var stdout = new StringWriter();
            var jsonLines = new JsonLinesOutput(stdout);
            jsonLines.Start(sessionId, "p", AgentMode.Ask);
            invoker.CallStarted += call => jsonLines.ToolCallStarted(call);
            invoker.CallCompleted += call => jsonLines.ToolCallCompleted(call);

            using var terminal = new OneShotTerminal(stdout, new StringWriter(), onExit: _ => { }, jsonLines: jsonLines);
            var client = FunctionInvocation.Wrap(model, settings, invoker);

            string sessionPath;
            CodeNinja.Session.Session session;
            TurnResult turnResult;
            using (var store = SessionStore.Create(folder, sessionId, () => new SessionHeader(sessionId, "/tmp/repo", "p", hashes)))
            {
                session = new CodeNinja.Session.Session("/tmp/repo", _dummyProfile, sessionId, store);
                turnResult = await new TurnLoop(session, client, terminal, [probe], invoker).RunTurnAsync("Run probe", _dummyPrefix);
                sessionPath = store.FilePath;
            }

            // 1. Turn continued to round 2 and succeeded; opaque call never executed, valid sibling did.
            Assert.True(turnResult.IsSuccess, turnResult.Error?.ToString());
            Assert.Equal("Recovered after validation error.", turnResult.AssistantMessage?.Text);
            Assert.Equal(2, request);
            Assert.Equal(["ok.txt"], executedPaths);

            // 2. Round 2 saw the recoverable validation error for call_bad and the success result for call_ok.
            var badRound2 = Assert.Single(seenRound2Results, r => r.CallId == "call_bad");
            Assert.StartsWith("error: invalid arguments for Probe: argument 'opaque' has no JSON form", badRound2.Text);
            Assert.Contains(typeof(ThrowingOpaque).FullName!, badRound2.Text);
            var okRound2 = Assert.Single(seenRound2Results, r => r.CallId == "call_ok");
            Assert.Equal("ok:ok.txt", okRound2.Text);

            // 3. JSONL output emitted toolCall + toolResult for BOTH calls without dropping the rejected call.
            var events = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement.Clone())
                .ToArray();
            var badToolCall = Assert.Single(events, e => e.GetProperty("type").GetString() == "toolCall" && e.GetProperty("id").GetString() == "call_bad");
            Assert.Equal("Probe", badToolCall.GetProperty("name").GetString());
            Assert.Equal("blocked.txt", badToolCall.GetProperty("input").GetProperty("path").GetString());
            Assert.Equal(typeof(ThrowingOpaque).FullName,
                badToolCall.GetProperty("input").GetProperty("opaque").GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());
            Assert.Equal("kept", badToolCall.GetProperty("input").GetProperty("nested")[0].GetString());
            Assert.Equal(typeof(ThrowingOpaque).FullName,
                badToolCall.GetProperty("input").GetProperty("nested")[1].GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());

            var badToolResult = Assert.Single(events, e => e.GetProperty("type").GetString() == "toolResult" && e.GetProperty("id").GetString() == "call_bad");
            Assert.Equal("failed", badToolResult.GetProperty("outcome").GetString());
            Assert.StartsWith("error: invalid arguments for Probe:", badToolResult.GetProperty("result").GetString());

            var okToolCall = Assert.Single(events, e => e.GetProperty("type").GetString() == "toolCall" && e.GetProperty("id").GetString() == "call_ok");
            Assert.Equal(traceId.ToString(), okToolCall.GetProperty("input").GetProperty("traceId").GetString());
            var okToolResult = Assert.Single(events, e => e.GetProperty("type").GetString() == "toolResult" && e.GetProperty("id").GetString() == "call_ok");
            Assert.Equal("succeeded", okToolResult.GetProperty("outcome").GetString());

            // 4. Persisted session reloads cleanly with call IDs, preserved valid siblings, deterministic placeholder and error result.
            var (opened, loaded) = SessionStore.Open(sessionPath);
            using (opened)
            {
                Assert.Equal(3, loaded.Units.Count);
                var calls = loaded.Units[1].Messages[0].Contents.OfType<FunctionCallContent>().ToList();
                Assert.Equal(["call_bad", "call_ok"], calls.Select(c => c.CallId));
                Assert.Equal("blocked.txt", Assert.IsType<System.Text.Json.JsonElement>(calls[0].Arguments!["path"]).GetString());
                Assert.Equal(typeof(ThrowingOpaque).FullName,
                    Assert.IsType<System.Text.Json.JsonElement>(calls[0].Arguments!["opaque"]).GetProperty(MeaiJson.UnsupportedTypeProperty).GetString());
                Assert.Equal(traceId.ToString(), Assert.IsType<System.Text.Json.JsonElement>(calls[1].Arguments!["traceId"]).GetString());

                var persistedResults = loaded.Units[1].Messages[1].Contents.OfType<FunctionResultContent>().ToList();
                Assert.Equal(["call_bad", "call_ok"], persistedResults.Select(r => r.CallId));
                Assert.StartsWith("error: invalid arguments for Probe:", persistedResults[0].Result?.ToString());
                Assert.Equal("ok:ok.txt", persistedResults[1].Result?.ToString());

                // 5. Committed and reloaded history both work with /context and provider replay without throwing.
                var reloadedTranscript = loaded.Units.SelectMany(u => u.Messages).ToList();
                Assert.True(ContextUsage.MeasureParts(new PrefixParts("", ""), [probe], [], session.Transcript)[^1].Tokens > 0);
                Assert.True(ContextUsage.MeasureParts(new PrefixParts("", ""), [probe], [], reloadedTranscript)[^1].Tokens > 0);

                var replayHandler = CodeNinja.Tests.Providers.ResponsesHandler.Streams(
                    """data: {"choices":[{"delta":{"content":"replayed"},"finish_reason":"stop"}]}""" + "\n\ndata: [DONE]\n\n");
                using var replayClient = new ChatCompletionsClient(new HttpClient(replayHandler), _dummyProfile);
                var replay = await replayClient.GetResponseAsync([_dummyPrefix, .. reloadedTranscript]);
                Assert.Equal("replayed", replay.Text);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
