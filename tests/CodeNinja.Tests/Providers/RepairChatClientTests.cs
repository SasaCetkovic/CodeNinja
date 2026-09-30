using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Providers;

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
        Tools = [ReadTool.Create(), new ToolFunction("Grep", "g", """{"type":"object"}""", "read", (_, _) => Task.FromResult(""))]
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

    private static bool IsMarker(ChatResponseUpdate u) => u.AdditionalProperties?.ContainsKey(RepairChatClient.DiscardKey) == true;

    private static string Arg(FunctionCallContent fcc, string key) => fcc.Arguments![key] switch
    {
        string s => s,
        JsonElement je => je.GetString()!,
        var o => o!.ToString()!
    };

    [Fact]
    public void InvalidToolCallName_MatchesReservedToolName()
    {
        // Providers duplicates the literal because it may not reference Tools; this pins the contract.
        Assert.Equal(InvalidToolCallTool.Name, RepairChatClient.InvalidToolCallName);
    }

    [Fact]
    public async Task ValidCalls_PassThroughUnchanged_OneRequest()
    {
        var call = Call("c1", "Read", """{"file_path":"/a"}""");
        var inner = new AttemptsClient([Text("m1", "hi"), Calls("m1", call), Finish("m1", ChatFinishReason.ToolCalls)]);
        var repair = new RepairChatClient(inner, 2);

        var updates = await Collect(repair);

        Assert.Single(inner.Requests);
        Assert.DoesNotContain(updates, IsMarker);
        Assert.Same(call, updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single());
    }

    [Fact]
    public async Task UnknownTool_RetriedThenSuccess_MarkerBetweenAttempts()
    {
        var inner = new AttemptsClient(
            [Text("m1", "partial"), Calls("m1", Call("c1", "Foo", "{}"))],
            [Text("m2", "done"), Calls("m2", Call("c2", "Read", """{"file_path":"/a"}"""))]);
        DiscardedAttempt? discarded = null;
        var repair = new RepairChatClient(inner, 2, a => discarded = a);

        var updates = await Collect(repair);

        Assert.Equal(2, inner.Requests.Count);
        Assert.Equal(4, updates.Count);
        Assert.Equal("partial", updates[0].Text);

        var marker = updates[1];
        Assert.True(IsMarker(marker));
        Assert.Equal(ChatRole.Assistant, marker.Role);
        Assert.Equal("m1", marker.MessageId);
        Assert.Empty(marker.Contents);
        Assert.Equal("m1", marker.AdditionalProperties![RepairChatClient.DiscardKey]);
        Assert.Equal("unknown tool 'Foo'", marker.AdditionalProperties[RepairChatClient.RetryReasonKey]);

        Assert.Equal("done", updates[2].Text);
        Assert.Equal("c2", updates[3].Contents.OfType<FunctionCallContent>().Single().CallId);
        Assert.DoesNotContain(updates, u => u.Contents.OfType<FunctionCallContent>().Any(c => c.CallId == "c1"));

        Assert.NotNull(discarded);
        Assert.Equal("m1", discarded!.MessageId);
        Assert.Equal(1, discarded.Attempt);
        Assert.Equal("unknown tool 'Foo'", discarded.Reason);
        Assert.Equal("partial", discarded.Text);
        Assert.Equal(new DiscardedCall("c1", "Foo", "{}"), Assert.Single(discarded.Calls));
    }

    [Fact]
    public async Task EmptyToolCallsFinish_Exhausted_SynthesizesInvalidCallWithBlankName()
    {
        var inner = new AttemptsClient(
            [Finish("m1", ChatFinishReason.ToolCalls)],
            [Finish("m2", ChatFinishReason.ToolCalls)]);
        var reasons = new List<string>();
        var repair = new RepairChatClient(inner, 1, a => reasons.Add(a.Reason));

        var updates = await Collect(repair);

        Assert.Equal(2, inner.Requests.Count);
        Assert.Equal(["tool_calls finish with no tool calls"], reasons);
        var last = updates[^1];
        Assert.Equal("m2", last.MessageId);
        var fcc = last.Contents.OfType<FunctionCallContent>().Single();
        Assert.Equal("InvalidToolCall", fcc.Name);
        Assert.StartsWith("call_", fcc.CallId);
        Assert.Equal("", Arg(fcc, "name"));
        Assert.Equal("", Arg(fcc, "raw"));
    }

    [Fact]
    public async Task UnparseableArguments_Exhausted_RewrittenKeepingCallId()
    {
        const string raw = """{"file_path":""";
        var inner = new AttemptsClient(
            [Calls("m1", Call("c1", "Read", raw))],
            [Calls("m2", Call("c2", "Read", raw))]);
        var reasons = new List<string>();
        var repair = new RepairChatClient(inner, 1, a => reasons.Add(a.Reason));

        var updates = await Collect(repair);

        Assert.Equal(["unparseable arguments for Read"], reasons);
        var fcc = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        Assert.Equal("c2", fcc.CallId);
        Assert.Equal("InvalidToolCall", fcc.Name);
        Assert.Equal("Read", Arg(fcc, "name"));
        Assert.Equal(raw, Arg(fcc, "raw"));
    }

    [Fact]
    public async Task ReasoningEmbeddedCall_Exhausted_RawFromFirstMarker()
    {
        var inner = new AttemptsClient(
            [Reasoning("m1", "I should call <tool_call>{\"name\":\"Read\"}"), Finish("m1", ChatFinishReason.Stop)]);
        var repair = new RepairChatClient(inner, 0);

        var updates = await Collect(repair);

        Assert.Single(inner.Requests);
        Assert.DoesNotContain(updates, IsMarker);
        Assert.Equal("I should call <tool_call>{\"name\":\"Read\"}", updates[0].Contents.OfType<TextReasoningContent>().Single().Text);
        var fcc = updates[^1].Contents.OfType<FunctionCallContent>().Single();
        Assert.Equal("m1", updates[^1].MessageId);
        Assert.Equal("", Arg(fcc, "name"));
        Assert.Equal("<tool_call>{\"name\":\"Read\"}", Arg(fcc, "raw"));
    }

    [Theory]
    [InlineData("<function=Read>")]
    [InlineData("<|tool_call_begin|>")]
    [InlineData("<|tool_calls_section_begin|>")]
    [InlineData("<｜tool▁call▁begin｜>")]
    [InlineData("<｜tool▁calls▁begin｜>")]
    public async Task ReasoningMarkers_TriggerRetry(string marker)
    {
        var inner = new AttemptsClient([Reasoning("m1", "x " + marker)], [Text("m2", "ok")]);
        var reasons = new List<string>();
        var repair = new RepairChatClient(inner, 1, a => reasons.Add(a.Reason));

        await Collect(repair);

        Assert.Equal(["tool call inside reasoning"], reasons);
    }

    [Fact]
    public async Task BlankName_ReasonIsNoName()
    {
        var inner = new AttemptsClient([Calls("m1", Call("c1", "", "{}"))], [Text("m2", "ok")]);
        var reasons = new List<string>();
        var repair = new RepairChatClient(inner, 1, a => reasons.Add(a.Reason));

        await Collect(repair);

        Assert.Equal(["tool call with no name"], reasons);
    }

    [Fact]
    public async Task Mixed_Exhausted_OnlyUnknownCallRewritten()
    {
        var valid = Call("c1", "Read", """{"file_path":"/a"}""");
        var unknown = Call("c2", "Foo", """{"x":1}""");
        var inner = new AttemptsClient([Calls("m1", valid, unknown)], [Calls("m2", valid, unknown)]);
        var repair = new RepairChatClient(inner, 1);

        var updates = await Collect(repair);

        Assert.Equal(2, inner.Requests.Count);
        var calls = updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().ToList();
        Assert.Equal(2, calls.Count);
        Assert.Same(valid, calls[0]);
        Assert.Equal("c2", calls[1].CallId);
        Assert.Equal("InvalidToolCall", calls[1].Name);
        Assert.Equal("Foo", Arg(calls[1], "name"));
        Assert.Equal("""{"x":1}""", Arg(calls[1], "raw"));
    }

    [Fact]
    public async Task MaxRepairsZero_NoMarkerNoReRequest_RewritesImmediately()
    {
        var inner = new AttemptsClient([Calls("m1", Call("c1", "Foo", "{}"))]);
        bool discarded = false;
        var repair = new RepairChatClient(inner, 0, _ => discarded = true);

        var updates = await Collect(repair);

        Assert.Single(inner.Requests);
        Assert.False(discarded);
        Assert.DoesNotContain(updates, IsMarker);
        Assert.Equal("InvalidToolCall", updates.SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single().Name);
    }

    [Fact]
    public async Task InnerThrowsOnRetry_ExceptionPropagates()
    {
        var inner = new AttemptsClient((i, _) => i == 0
            ? new[] { Calls("m1", Call("c1", "Foo", "{}")) }.ToAsyncEnumerable()
            : Throwing());
        var repair = new RepairChatClient(inner, 2);

        await Assert.ThrowsAsync<TurnFailureException>(() => Collect(repair));

        static async IAsyncEnumerable<ChatResponseUpdate> Throwing()
        {
            await Task.Yield();
            throw new TurnFailureException("boom");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    [Fact]
    public async Task TextUpdate_IsYieldedBeforeInnerStreamCompletes()
    {
        var release = new TaskCompletionSource();
        var inner = new AttemptsClient((_, ct) => Gated(release.Task));
        var repair = new RepairChatClient(inner, 2);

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
    public async Task LaterRequests_FilterDiscardedMessages_AndRetryResendsSameMessages()
    {
        var inner = new AttemptsClient(
            [Text("m1", "bad"), Calls("m1", Call("c1", "Foo", "{}"))],
            [Calls("m2", Call("c2", "Read", """{"file_path":"/a"}"""))],
            [Text("m3", "ok")]);
        var repair = new RepairChatClient(inner, 2);

        var first = new List<ChatMessage> { new(ChatRole.User, "q") };
        await Collect(repair, first);
        Assert.Equal(inner.Requests[0].Select(m => m.Text), inner.Requests[1].Select(m => m.Text));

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

    [Fact]
    public async Task GetResponseAsync_AggregatesWithoutMarkersOrDiscardedContent()
    {
        var inner = new AttemptsClient([Text("m1", "partial"), Calls("m1", Call("c1", "Foo", "{}"))], [Text("m2", "done")]);
        var repair = new RepairChatClient(inner, 2);

        var response = await repair.GetResponseAsync([new ChatMessage(ChatRole.User, "q")], Options);

        Assert.Equal("done", response.Text);
        Assert.DoesNotContain(response.Messages, m => m.MessageId == "m1");
    }
}
