using System.Runtime.CompilerServices;
using System.Text.Json;
using CodeNinja.Providers;
using CodeNinja.Session;
using Microsoft.Extensions.AI;
using Xunit;

namespace CodeNinja.Tests.Providers;

public class ProviderDiagnosticsChatClientTests
{
    private sealed class ScriptedClient : IChatClient
    {
        private readonly Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> _stream;

        public ScriptedClient(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> stream) => _stream = stream;

        public int Requests { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests++;
            return _stream(cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fireworks", null, "inner-model") : null;

        public void Dispose() { }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Play(IEnumerable<ChatResponseUpdate> updates, Exception? fail = null)
    {
        foreach (var update in updates)
        {
            await Task.Yield();
            yield return update;
        }

        if (fail != null)
        {
            throw fail;
        }
    }

    private static ChatResponseUpdate[] OkStream() =>
    [
        new() { Role = ChatRole.Assistant, MessageId = "m1", Contents = [new TextReasoningContent("think")] },
        new() { Role = ChatRole.Assistant, MessageId = "m1", Contents = [new TextContent("answer")], FinishReason = ChatFinishReason.Stop },
        new()
        {
            Role = ChatRole.Assistant,
            MessageId = "m1",
            Contents = [new UsageContent(new UsageDetails
            {
                InputTokenCount = 300,
                OutputTokenCount = 40,
                CachedInputTokenCount = 256,
                ReasoningTokenCount = 12
            })]
        }
    ];

    private static readonly List<ChatMessage> Messages = [new(ChatRole.User, "go")];

    [Fact]
    public async Task OkStream_RecordsModelFinishReasonAndTokens_AndPassesUpdatesThroughUnchanged()
    {
        var script = OkStream();
        var records = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(new ScriptedClient(_ => Play(script)), records.Add);

        var seen = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(Messages, new ChatOptions { ModelId = "options-model" }))
        {
            seen.Add(update);
        }

        Assert.Equal(script.Length, seen.Count);
        for (int i = 0; i < script.Length; i++)
        {
            Assert.Same(script[i], seen[i]);
        }

        var record = Assert.Single(records);
        Assert.Equal(new ProviderCallRecord("options-model", "ok", "stop", 300, 256, 40, 12), record);
    }

    [Fact]
    public async Task ModelFallsBackToInnerMetadata_AndMissingUsageGivesNullTokens()
    {
        var records = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(
            new ScriptedClient(_ => Play([new() { Role = ChatRole.Assistant, Contents = [new TextContent("hi")], FinishReason = ChatFinishReason.Stop }])),
            records.Add);

        await foreach (var _ in client.GetStreamingResponseAsync(Messages)) { }

        Assert.Equal(new ProviderCallRecord("inner-model", "ok", "stop", null, null, null, null), Assert.Single(records));
    }

    [Fact]
    public async Task FailingStream_RecordsTruncatedErrorAndRethrowsTheSameException()
    {
        var failure = new HttpRequestException("Provider returned HTTP 400 (Bad Request): " + new string('x', 900));
        var records = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(
            new ScriptedClient(_ => Play([new() { Role = ChatRole.Assistant, Contents = [new TextContent("partial")] }], failure)),
            records.Add);

        var seen = new List<ChatResponseUpdate>();
        var thrown = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Messages))
            {
                seen.Add(update);
            }
        });

        Assert.Same(failure, thrown);
        Assert.Single(seen);
        var record = Assert.Single(records);
        Assert.Equal("error", record.Outcome);
        Assert.Equal("inner-model", record.Model);
        Assert.Equal(500, record.Error!.Length);
        Assert.StartsWith("Provider returned HTTP 400", record.Error);
    }

    [Fact]
    public async Task Cancellation_IsNotRecorded()
    {
        using var cts = new CancellationTokenSource();
        var records = new List<ProviderCallRecord>();

        async IAsyncEnumerable<ChatResponseUpdate> Cancelling([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("a")] };
            cts.Cancel();
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("b")] };
        }

        using var client = new ProviderDiagnosticsChatClient(new ScriptedClient(ct => Cancelling(ct)), records.Add);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(Messages, cancellationToken: cts.Token)) { }
        });

        Assert.Empty(records);
    }

    [Fact]
    public async Task OperationCanceledWithLiveToken_IsRecordedAsError_AndRethrown()
    {
        // e.g. an HttpClient timeout: the caller did not cancel.
        var timeout = new TaskCanceledException();
        var records = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(new ScriptedClient(_ => Play([], timeout)), records.Add);

        var thrown = await Assert.ThrowsAsync<TaskCanceledException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(Messages)) { }
        });

        Assert.Same(timeout, thrown);
        Assert.Equal("error", Assert.Single(records).Outcome);
    }

    [Fact]
    public async Task NonCancellationExceptionAfterCallerCancelled_IsNotRecorded_AndRethrown()
    {
        using var cts = new CancellationTokenSource();
        var aborted = new IOException("socket aborted");
        var records = new List<ProviderCallRecord>();

        async IAsyncEnumerable<ChatResponseUpdate> AbortedSocket()
        {
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("a")] };
            cts.Cancel();
            await Task.Yield();
            throw aborted;
        }

        using var client = new ProviderDiagnosticsChatClient(new ScriptedClient(_ => AbortedSocket()), records.Add);

        var thrown = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(Messages, cancellationToken: cts.Token)) { }
        });

        Assert.Same(aborted, thrown);
        Assert.Empty(records);
    }

    [Fact]
    public async Task SynchronousThrowFromInnerClient_IsRecordedAsError_AndRethrown()
    {
        var failure = new InvalidOperationException("no stream");
        var records = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(new ScriptedClient(_ => throw failure), records.Add);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(Messages)) { }
        });

        Assert.Same(failure, thrown);
        var record = Assert.Single(records);
        Assert.Equal("error", record.Outcome);
        Assert.Equal("no stream", record.Error);
    }

    [Fact]
    public async Task GetResponseAsync_DelegatesViaStreaming_AndCarriesUsage()
    {
        var records = new List<ProviderCallRecord>();
        var inner = new ScriptedClient(_ => Play(OkStream()));
        using var client = new ProviderDiagnosticsChatClient(inner, records.Add);

        var response = await client.GetResponseAsync(Messages);

        Assert.Equal(1, inner.Requests);
        Assert.Equal("answer", response.Text);
        Assert.Equal(256, response.Usage?.CachedInputTokenCount);
        Assert.Single(records);
    }

    [Fact]
    public async Task RepairedAttempt_IsOneProviderRecordPerAttemptPlusOneRetry()
    {
        int attempt = 0;
        var inner = new ScriptedClient(_ => ++attempt == 1
            ? Play([new() { Role = ChatRole.Assistant, MessageId = "bad", FinishReason = ChatFinishReason.ToolCalls }])
            : Play(OkStream()));
        var records = new List<ProviderCallRecord>();
        var retries = new List<DiscardedAttempt>();
        using var client = new RepairChatClient(new ProviderDiagnosticsChatClient(inner, records.Add), 2, retries.Add);

        await foreach (var _ in client.GetStreamingResponseAsync(Messages)) { }

        Assert.Equal(2, inner.Requests);
        Assert.Single(retries);
        Assert.Equal(["tool_calls", "stop"], records.Select(r => r.FinishReason));
        Assert.All(records, r => Assert.Equal("ok", r.Outcome));
    }

    [Fact]
    public async Task CallbackFailure_NeverBreaksTheStream()
    {
        using var client = new ProviderDiagnosticsChatClient(
            new ScriptedClient(_ => Play(OkStream())),
            _ => throw new InvalidOperationException("diagnostics down"));

        int count = 0;
        await foreach (var _ in client.GetStreamingResponseAsync(Messages)) count++;

        Assert.Equal(3, count);
    }

    [Fact]
    public void Records_AreLoggedAsCamelCaseProviderEvents()
    {
        string folder = Path.Combine(Path.GetTempPath(), "provider_diag_" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new DiagnosticsLog(folder, "s1");
            log.Write("provider", new ProviderCallRecord("m", "ok", "tool_calls", 300, 256, 40, null));
            log.Write("provider", new ProviderCallRecord("m", "error", null, null, null, null, null, "boom"));

            var lines = File.ReadAllLines(log.FilePath).Select(l => JsonDocument.Parse(l).RootElement).ToList();
            Assert.Equal("provider", lines[0].GetProperty("kind").GetString());
            Assert.Equal("ok", lines[0].GetProperty("outcome").GetString());
            Assert.Equal("tool_calls", lines[0].GetProperty("finishReason").GetString());
            Assert.Equal(300, lines[0].GetProperty("inputTokens").GetInt64());
            Assert.Equal(256, lines[0].GetProperty("cachedInputTokens").GetInt64());
            Assert.Equal(40, lines[0].GetProperty("outputTokens").GetInt64());
            Assert.Equal(JsonValueKind.Null, lines[0].GetProperty("reasoningTokens").ValueKind);
            Assert.False(lines[0].TryGetProperty("error", out _));
            Assert.Equal("boom", lines[1].GetProperty("error").GetString());
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }
}
