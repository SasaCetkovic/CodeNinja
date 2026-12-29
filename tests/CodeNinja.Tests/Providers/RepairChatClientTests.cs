using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Exceptions;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Providers;

/// <summary>
/// The repair decorator: valid attempts pass through, a malformed attempt is discarded behind a marker and re-requested,
/// and once repairs run out each malformed call is rewritten to the reserved InvalidToolCall tool.
/// </summary>
public class RepairChatClientTests
{
    /// <summary>
    /// Inner client that plays one scripted attempt per request and records each request's messages.
    /// </summary>
    private sealed class AttemptsClient : IChatClient
    {
        private readonly Func<int, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> _attempt;

        public AttemptsClient(params ChatResponseUpdate[][] attempts)
            : this((i, _) => attempts[i].ToAsyncEnumerable())
        {
        }

        public AttemptsClient(Func<int, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> attempt)
        {
            _attempt = attempt;
        }

        public List<List<ChatMessage>> Requests { get; } = new();

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            return _attempt(Requests.Count - 1, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static readonly ChatOptions Options = new()
    {
        Tools = [ReadTool.Create(), new ToolFunction("Grep", "g", """{"type":"object"}""", ToolAccess.Read, (_, _) => Task.FromResult(""))]
    };

    private static ChatResponseUpdate Text(string id, string text) =>
        new() { Role = ChatRole.Assistant, MessageId = id, Contents = [new TextContent(text)] };

    private static ChatResponseUpdate Reasoning(string id, string text) =>
        new() { Role = ChatRole.Assistant, MessageId = id, Contents = [new TextReasoningContent(text)] };

    private static ChatResponseUpdate Finish(string id, ChatFinishReason reason) =>
        new() { Role = ChatRole.Assistant, MessageId = id, FinishReason = reason };

    private static FunctionCallContent Call(string callId, string name, string raw)
    {
        var accumulator = new ToolCallAccumulator();
        accumulator.AddDelta(0, callId, name, raw);
        return accumulator.GetFunctionCalls().Single();
    }

    private static ChatResponseUpdate Calls(string id, params FunctionCallContent[] calls) =>
        new() { Role = ChatRole.Assistant, MessageId = id, Contents = calls.Cast<AIContent>().ToList() };

    private static async Task<List<ChatResponseUpdate>> Collect(IChatClient client, IEnumerable<ChatMessage>? messages = null)
    {
        var list = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync(messages ?? [new ChatMessage(ChatRole.User, "q")], Options))
        {
            list.Add(u);
        }
        return list;
    }

    private static bool IsMarker(ChatResponseUpdate u) => RepairChatClient.IsDiscardMarker(u, out _);

    private static string Arg(FunctionCallContent fcc, string key) => fcc.Arguments![key] switch
    {
        string s => s,
        JsonElement je => je.GetString()!,
        var o => o!.ToString()!
    };

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(7, 3)]
    public async Task EmptyStops_ExhaustTheSmallerOfTwoAndMaxRepairs_WithoutLeakingReasoning(int limit, int attempts)
    {
        var inner = new AttemptsClient(Enumerable.Range(1, attempts).Select(i => new[]
        {
            Reasoning($"m{i}", "private reasoning"), Text($"m{i}", "\u2003\n "), Finish($"m{i}", ChatFinishReason.Stop)
        }).ToArray());
        var log = new SinkLoggers.RecordingSink();
        var discarded = new List<DiscardedAttempt>();
        using var repair = new RepairChatClient(inner, limit, log.LoggerFor<RepairChatClient>(), discarded.Add);
        var error = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(repair));
        Assert.Equal(attempts - 1, discarded.Count);
        Assert.All(discarded, d => Assert.Empty(d.Reasoning));
        Assert.Contains("empty reply", error.Message);
        Assert.Equal(attempts, inner.Requests.Count);
        Assert.Equal(attempts, log.Events.Count);
        for (var index = 0; index < attempts; index++)
        {
            var entry = log.Events[index];
            Assert.Equal("recovery", entry.Kind);
            var fields = Assert.IsType<JsonObject>(entry.Fields);
            Assert.Equal(index + 1, fields["attempt"]!.GetValue<int>());
            Assert.Equal("emptyReply", fields["cause"]!.GetValue<string>());
            Assert.Equal(index == attempts - 1 ? "exhausted" : "retry", fields["disposition"]!.GetValue<string>());
            Assert.DoesNotContain("private reasoning", fields.ToJsonString());
        }
    }

    [Fact]
    public async Task EmptyAndMalformedAttempts_ShareTheSameBudget()
    {
        var inner = new AttemptsClient([Finish("m1", ChatFinishReason.ToolCalls)], [Finish("m2", ChatFinishReason.Stop)]);
        using var repair = new RepairChatClient(inner, 1, NullLogger<RepairChatClient>.Instance);
        await Assert.ThrowsAsync<TurnFailureException>(() => Collect(repair));
        Assert.Equal(2, inner.Requests.Count);
    }

    [Fact]
    public async Task EmptyThenMalformed_ReportsTheInvalidToolFallbackRatherThanAnAcceptedReply()
    {
        var inner = new AttemptsClient([Finish("m1", ChatFinishReason.Stop)], [Finish("m2", ChatFinishReason.ToolCalls)]);
        var log = new SinkLoggers.RecordingSink();
        using var repair = new RepairChatClient(inner, 1, log.LoggerFor<RepairChatClient>());
        var updates = await Collect(repair);
        Assert.Equal("InvalidToolCall", Assert.Single(updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>()).Name);
        Assert.Equal(["retry", "invalidToolCall"], log.Events.Select(e => Assert.IsType<JsonObject>(e.Fields)["disposition"]!.GetValue<string>()));
    }

    [Fact]
    public async Task EmptyAttemptsWithoutIds_CollectedAnswerExcludesDiscardedUpdates()
    {
        var inner = new AttemptsClient([], [new ChatResponseUpdate { Contents = [new TextReasoningContent("discard")] }],
            [Text("m3", "accepted")]);
        using var repair = new RepairChatClient(inner, 2, NullLogger<RepairChatClient>.Instance);
        var answer = await repair.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], Options);
        Assert.Equal(3, inner.Requests.Count);
        Assert.Equal("accepted", answer.Text);
        Assert.IsType<TextContent>(Assert.Single(Assert.Single(answer.Messages).Contents));
    }

    [Fact]
    public async Task CancellationAtTheEmptyMarker_StopsBeforeAnotherRequest()
    {
        using var cts = new CancellationTokenSource();
        var inner = new AttemptsClient([Finish("m1", ChatFinishReason.Stop)]);
        var log = new SinkLoggers.RecordingSink();
        using var repair = new RepairChatClient(inner, 2, log.LoggerFor<RepairChatClient>());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in repair.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "q")], Options, cts.Token))
            {
                if (IsMarker(update)) await cts.CancelAsync();
            }
        });
        Assert.Single(inner.Requests);
        Assert.Equal("canceled", Assert.IsType<JsonObject>(log.Events[^1].Fields)["disposition"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("length")]
    [InlineData("content_filter")]
    [InlineData("refusal")]
    public async Task TruncatedOrFilteredCall_DoesNotRetryOrReleaseTheCall(string reason)
    {
        var inner = new AttemptsClient([Reasoning("m1", "<tool_call>"), Calls("m1", Call("c1", "Read", "{}")), Finish("m1", new ChatFinishReason(reason))]);
        using var repair = new RepairChatClient(inner, 2, NullLogger<RepairChatClient>.Instance);
        await Assert.ThrowsAsync<TurnFailureException>(async () =>
        {
            await foreach (var update in repair.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "q")], Options))
            {
                Assert.Empty(update.Contents.OfType<FunctionCallContent>());
                Assert.False(IsMarker(update));
            }
        });
        Assert.Single(inner.Requests);
    }

    [Fact]
    public async Task ValidCalls_PassThroughUnchanged_OneRequest()
    {
        var call = Call("c1", "Read", """{"file_path":"/a"}""");
        var inner = new AttemptsClient([Text("m1", "hi"), Calls("m1", call), Finish("m1", ChatFinishReason.ToolCalls)]);
        var repair = new RepairChatClient(inner, 2, NullLogger<RepairChatClient>.Instance);

        var updates = await Collect(repair);

        Assert.Single(inner.Requests);
        Assert.DoesNotContain(updates, IsMarker);
        Assert.Same(call, updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single());
    }

    [Theory]
    [InlineData("unknown tool")]
    [InlineData("no name")]
    [InlineData("unparseable")]
    [InlineData("empty tool_calls")]
    // A tool call written into the reasoning, in each model family's markup.
    [InlineData("<tool_call>")]
    [InlineData("<function=Read>")]
    [InlineData("<|tool_call_begin|>")]
    [InlineData("<|tool_calls_section_begin|>")]
    [InlineData("<｜tool▁call▁begin｜>")]
    [InlineData("<｜tool▁calls▁begin｜>")]
    public async Task MalformedAttempt_IsRetried_WithAMarkerBetweenTheAttempts_AndReported(string kind)
    {
        FunctionCallContent? bad = kind switch
        {
            "unknown tool" => Call("c1", "Foo", "{}"),
            "no name" => Call("c1", "", "{}"),
            "unparseable" => Call("c1", "Read", """{"file_path":"""),
            _ => null
        };
        var malformed = bad is not null ? Calls("m1", bad)
            : kind == "empty tool_calls" ? Finish("m1", ChatFinishReason.ToolCalls)
            : Reasoning("m1", "x " + kind);
        var inner = new AttemptsClient(
            [Text("m1", "partial"), malformed],
            [Text("m2", "done"), Calls("m2", Call("c2", "Read", """{"file_path":"/a"}"""))]);
        var discarded = new List<DiscardedAttempt>();
        var log = new SinkLoggers.RecordingSink();
        var repair = new RepairChatClient(inner, 2, log.LoggerFor<RepairChatClient>(), discarded.Add);

        var updates = await Collect(repair);

        Assert.Equal(2, inner.Requests.Count);
        Assert.Equal(inner.Requests[0], inner.Requests[1].SkipLast(1));
        var hint = inner.Requests[1][^1];
        Assert.Equal(ChatRole.System, hint.Role);
        Assert.Contains(kind switch
        {
            "unknown tool" => "not recognized",
            "no name" => "missing",
            "unparseable" => "JSON object",
            _ => "native tool-calling interface"
        }, hint.Text);
        Assert.DoesNotContain("partial", hint.Text);
        Assert.DoesNotContain("Foo", hint.Text);
        Assert.DoesNotContain("file_path", hint.Text);
        Assert.DoesNotContain(kind, hint.Text);
        var logged = Assert.Single(log.Events);
        Assert.Equal("retry", logged.Kind);
        Assert.Same(Assert.Single(discarded), logged.Fields);
        // The first attempt's text streamed live, then its marker, then the second attempt.
        int markerAt = Assert.Single(Enumerable.Range(0, updates.Count), i => IsMarker(updates[i]));
        Assert.Equal("partial", updates[0].Text);
        Assert.All(updates.Take(markerAt), u => Assert.Equal("m1", u.MessageId));
        Assert.All(updates.Skip(markerAt + 1), u => Assert.Equal("m2", u.MessageId));
        Assert.Equal("done", string.Concat(updates.Skip(markerAt + 1).Select(u => u.Text)));
        Assert.Equal(["c2"], updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Select(c => c.CallId));

        var marker = updates[markerAt];
        Assert.Equal(ChatRole.Assistant, marker.Role);
        Assert.Equal("m1", marker.MessageId);
        Assert.Empty(marker.Contents);
        Assert.Equal("m1", marker.AdditionalProperties![RepairChatClient.DiscardKey]);

        var attempt = Assert.Single(discarded);
        Assert.Equal("m1", attempt.MessageId);
        Assert.Equal(1, attempt.Attempt);
        Assert.False(string.IsNullOrWhiteSpace(attempt.Reason));
        Assert.Equal(attempt.Reason, marker.AdditionalProperties[RepairChatClient.RetryReasonKey]);
        Assert.Equal("partial", attempt.Text);
        DiscardedCall[] calls = bad is null ? [] : [new DiscardedCall("c1", bad.Name, (string)bad.RawRepresentation!)];
        Assert.Equal(calls, attempt.Calls);
    }

    [Theory]
    [InlineData("unknown tool", 1)]
    [InlineData("unknown tool", 0)]
    [InlineData("unparseable", 1)]
    [InlineData("empty tool_calls", 1)]
    [InlineData("reasoning", 0)]
    public async Task RepairsExhausted_RewriteEachMalformedCallToInvalidToolCall_KeepingItsId_AndLeaveValidSiblingsAlone(string kind,
        int maxRepairs)
    {
        var valid = Call("c1", "Read", """{"file_path":"/a"}""");
        ChatResponseUpdate[] Attempt(string id) => kind switch
        {
            "unknown tool" => [Calls(id, valid, Call("c2", "Foo", """{"x":1}"""))],
            "unparseable" => [Calls(id, valid, Call("c2", "Read", """{"file_path":"""))],
            "empty tool_calls" => [Finish(id, ChatFinishReason.ToolCalls)],
            _ => [Reasoning(id, "I should call <tool_call>{\"name\":\"Read\"}"), Finish(id, ChatFinishReason.Stop)]
        };
        var inner = new AttemptsClient(Enumerable.Range(1, maxRepairs + 1).Select(i => Attempt($"m{i}")).ToArray());
        var discarded = new List<DiscardedAttempt>();
        var repair = new RepairChatClient(inner, maxRepairs, NullLogger<RepairChatClient>.Instance, discarded.Add);

        var updates = await Collect(repair);

        // maxRepairs 0 rewrites at once: no marker and no second request.
        Assert.Equal(maxRepairs + 1, inner.Requests.Count);
        Assert.Equal(maxRepairs, updates.Count(IsMarker));
        Assert.Equal(maxRepairs, discarded.Count);

        var last = updates[^1];
        Assert.Equal($"m{maxRepairs + 1}", last.MessageId);
        var calls = last.Contents.OfType<FunctionCallContent>().ToList();
        var invalid = calls[^1];
        Assert.Equal(InvalidToolCallTool.Create(["Read"]).Name, invalid.Name);
        switch (kind)
        {
            case "unknown tool":
            case "unparseable":
                Assert.Same(valid, calls[0]);
                Assert.Equal("c2", invalid.CallId);
                Assert.Equal(kind == "unknown tool" ? "Foo" : "Read", Arg(invalid, "name"));
                Assert.Equal(kind == "unknown tool" ? """{"x":1}""" : """{"file_path":""", Arg(invalid, "raw"));
                break;
            default:
                // No call to keep: a new id, no name, and the reasoning from its first tool-call marker as the raw text.
                Assert.Single(calls);
                Assert.StartsWith("call_", invalid.CallId);
                Assert.Equal("", Arg(invalid, "name"));
                Assert.Equal(kind == "reasoning" ? "<tool_call>{\"name\":\"Read\"}" : "", Arg(invalid, "raw"));
                break;
        }
    }

    [Fact]
    public async Task TextUpdate_IsYieldedBeforeInnerStreamCompletes()
    {
        var release = new TaskCompletionSource();
        var inner = new AttemptsClient((_, ct) => Gated(release.Task));
        var repair = new RepairChatClient(inner, 2, NullLogger<RepairChatClient>.Instance);

        await using var enumerator = repair.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "q")], Options).GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("live", enumerator.Current.Text);
        Assert.False(release.Task.IsCompleted);

        release.SetResult();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("rest", enumerator.Current.Text);
        Assert.False(await enumerator.MoveNextAsync());

        static async IAsyncEnumerable<ChatResponseUpdate> Gated(Task gate)
        {
            yield return Text("m1", "live");
            await gate;
            yield return Text("m1", "rest");
        }
    }

    [Fact]
    public async Task MalformedRetries_ReplaceTheHintAndNeverPromoteProviderText()
    {
        var inner = new AttemptsClient(
            [Calls("m1", Call("c1", "injected tool name", "{}"))],
            [Calls("m2", Call("c2", "Read", "injected invalid arguments"))],
            [Reasoning("m3", "<tool_call>injected reasoning")],
            [Finish("m4", ChatFinishReason.Stop)],
            [Text("m5", "done")]);
        using var repair = new RepairChatClient(inner, 4, NullLogger<RepairChatClient>.Instance);
        ChatMessage[] history = [new(ChatRole.System, "policy"), new(ChatRole.User, "q")];
        var result = await repair.GetResponseAsync(history, Options);
        Assert.Equal("done", result.Text);
        Assert.Equal(history, inner.Requests[0]);
        Assert.All(inner.Requests.Skip(1), request =>
        {
            Assert.Equal(history, request.SkipLast(1));
            Assert.Equal(ChatRole.System, request[^1].Role);
            Assert.DoesNotContain("injected", request[^1].Text);
        });
        Assert.Contains("case-sensitive", inner.Requests[1][^1].Text);
        Assert.Contains("JSON object", inner.Requests[2][^1].Text);
        Assert.DoesNotContain("case-sensitive", inner.Requests[2][^1].Text);
        Assert.Contains("native tool-calling interface", inner.Requests[3][^1].Text);
        Assert.DoesNotContain("JSON object", inner.Requests[3][^1].Text);
        Assert.Equal(inner.Requests[3], inner.Requests[4]); // An empty stop still retries the same request.
    }

    [Fact]
    public async Task MalformedAttemptWithoutTools_AsksForADirectAnswer()
    {
        var inner = new AttemptsClient([Finish("m1", ChatFinishReason.ToolCalls)], [Text("m2", "done")]);
        using var repair = new RepairChatClient(inner, 1, NullLogger<RepairChatClient>.Instance);
        await repair.GetResponseAsync([new ChatMessage(ChatRole.User, "q")]);
        Assert.Contains("without tool calls", inner.Requests[1][^1].Text);
    }

    [Fact]
    public async Task LaterRequests_FilterDiscardedMessages_AndOmitTheTemporaryHint()
    {
        var inner = new AttemptsClient(
            [Text("m1", "bad"), Calls("m1", Call("c1", "Foo", "{}"))],
            [Calls("m2", Call("c2", "Read", """{"file_path":"/a"}"""))],
            [Text("m3", "ok")]);
        var repair = new RepairChatClient(inner, 2, NullLogger<RepairChatClient>.Instance);

        var first = new List<ChatMessage> { new(ChatRole.User, "q") };
        await Collect(repair, first);
        Assert.Equal(first, inner.Requests[1].SkipLast(1));
        Assert.Equal(ChatRole.System, inner.Requests[1][^1].Role);

        var history = new List<ChatMessage>(first)
        {
            new(ChatRole.Assistant, "bad") { MessageId = "m1" },
            new(ChatRole.Assistant, [Call("c2", "Read", """{"file_path":"/a"}""")]) { MessageId = "m2" },
            new(ChatRole.Tool, [new FunctionResultContent("c2", "x")])
        };
        await Collect(repair, history);

        var third = inner.Requests[2];
        Assert.DoesNotContain(third, m => m.MessageId == "m1");
        Assert.Contains(third, m => m.MessageId == "m2");
        Assert.Equal(3, third.Count);
    }
}
