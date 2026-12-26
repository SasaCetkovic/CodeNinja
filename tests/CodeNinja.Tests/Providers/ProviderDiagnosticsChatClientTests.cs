using System.Runtime.CompilerServices;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CodeNinja.Tests.Providers;

/// <summary>
/// The provider diagnostics decorator: one record per streaming request (model, outcome, finish reason, tokens, a
/// truncated error), the stream and its exceptions passed through unchanged, and nothing recorded for a cancellation.
/// </summary>
public class ProviderDiagnosticsChatClientTests
{
    private sealed class ScriptedClient : IChatClient
    {
        private readonly Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> _stream;

        public ScriptedClient(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> stream) => _stream = stream;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            _stream(cancellationToken);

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
        var log = new SinkLoggers.RecordingSink();
        using var client = new ProviderDiagnosticsChatClient(new ScriptedClient(_ => Play(script)), log.LoggerFor<ProviderDiagnosticsChatClient>(), records.Add);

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
        var logged = Assert.Single(log.Events);
        Assert.Equal("provider", logged.Kind);
        Assert.Same(record, logged.Fields);
        Assert.Equal(new ProviderCallRecord("options-model", "ok", "stop", 300, 256, 40, 12), record);

        // A callback that fails never breaks the stream.
        using var failing = new ProviderDiagnosticsChatClient(new ScriptedClient(_ => Play(OkStream())), NullLogger<ProviderDiagnosticsChatClient>.Instance,
            _ => throw new InvalidOperationException("diagnostics down"));
        int count = 0;
        await foreach (var _ in failing.GetStreamingResponseAsync(Messages)) count++;
        Assert.Equal(script.Length, count);
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("synchronous")]
    // An OperationCanceledException the caller did not ask for (an HttpClient timeout) is an error.
    [InlineData("timeout")]
    public async Task FailingStream_RecordsTruncatedErrorAndRethrowsTheSameException(string kind)
    {
        Exception failure = kind switch
        {
            "stream" => new HttpRequestException("Provider returned HTTP 400 (Bad Request): " + new string('x', 900)),
            "synchronous" => new InvalidOperationException("no stream"),
            _ => new TaskCanceledException()
        };
        var records = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(new ScriptedClient(_ => kind == "synchronous"
            ? throw failure
            : Play([new() { Role = ChatRole.Assistant, Contents = [new TextContent("partial")] }], failure)), NullLogger<ProviderDiagnosticsChatClient>.Instance, records.Add);

        var seen = new List<ChatResponseUpdate>();
        var thrown = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Messages))
            {
                seen.Add(update);
            }
        });

        Assert.Same(failure, thrown);
        Assert.Equal(kind == "synchronous" ? 0 : 1, seen.Count);
        var record = Assert.Single(records);
        Assert.Equal("error", record.Outcome);
        Assert.Equal("inner-model", record.Model);
        Assert.Equal(failure.Message[..Math.Min(500, failure.Message.Length)], record.Error);
    }

    [Fact]
    public async Task Cancellation_ThatEndsTheStreamNormally_IsNotRecordedAsASuccess()
    {
        using var cts = new CancellationTokenSource();
        var records = new List<ProviderCallRecord>();
        using var client = new ProviderDiagnosticsChatClient(new ScriptedClient(_ => Play([new ChatResponseUpdate(ChatRole.Assistant, "partial")])),
            NullLogger<ProviderDiagnosticsChatClient>.Instance, records.Add);
        await foreach (var _ in client.GetStreamingResponseAsync(Messages, cancellationToken: cts.Token))
        {
            await cts.CancelAsync();
        }
        Assert.Empty(records);
    }

    [Theory]
    [InlineData(false)]
    // A failure after the caller canceled is a cancellation, whatever exception the aborted request surfaced as.
    [InlineData(true)]
    public async Task Cancellation_IsNotRecorded(bool socketAborted)
    {
        using var cts = new CancellationTokenSource();
        var records = new List<ProviderCallRecord>();
        var aborted = new IOException("socket aborted");

        async IAsyncEnumerable<ChatResponseUpdate> Cancelling([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("a")] };
            await cts.CancelAsync();
            await Task.Yield();
            if (socketAborted) throw aborted;
            ct.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new TextContent("b")] };
        }

        using var client = new ProviderDiagnosticsChatClient(new ScriptedClient(ct => Cancelling(ct)), NullLogger<ProviderDiagnosticsChatClient>.Instance, records.Add);

        var thrown = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(Messages, cancellationToken: cts.Token)) { }
        });

        if (socketAborted) Assert.Same(aborted, thrown);
        else Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.Empty(records);
    }
}
