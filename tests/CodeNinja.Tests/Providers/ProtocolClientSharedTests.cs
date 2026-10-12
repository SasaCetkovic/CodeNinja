using System.Diagnostics;
using System.Net;
using System.Text;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Providers.ChatGpt;
using CodeNinja.Tests.Providers.ChatGpt;
using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Providers;

/// <summary>
///     What the protocol clients share since B1: one retry loop (which now also retries a chat-completions connection that
///     drops before its first SSE event), one request body per request (A18), the UTF-8 event reader (A17), and the
///     clocks the ChatGPT store waits on.
/// </summary>
public sealed class ProtocolClientSharedTests
{
    private const string Chunk = """{"choices":[{"delta":{"content":"hello"},"finish_reason":"stop"}]}""";

    [Fact]
    public async Task ChatCompletions_ConnectionDropBeforeTheFirstEvent_IsRetried()
    {
        var requests = 0;
        using var client = Client((_, _) => ++requests == 1 ? Dropping() : Sse(Chunk));

        var updates = await Collect(client);

        Assert.Equal(2, requests);
        Assert.Equal("hello", string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)));
    }

    [Fact]
    public async Task ChatCompletions_ConnectionDropBeforeTheFirstEvent_OnEveryAttempt_FailsAsBefore()
    {
        var requests = 0;
        using var client = Client((_, _) =>
        {
            requests++;

            return Dropping();
        }, maxRetries: 2);

        var ex = await Assert.ThrowsAsync<IOException>(() => Collect(client));

        Assert.Equal("connection reset before the first event", ex.Message);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task ChatCompletions_Retry_SendsOneBody_BuiltOnce_AsUtf8Json()
    {
        var bodies = new List<string>();
        var contentTypes = new List<string?>();
        using var client = Client(async (request, ct) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            contentTypes.Add(request.Content.Headers.ContentType?.ToString());

            return bodies.Count == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Sse(Chunk);
        });
        var messages = new CountingMessages([new ChatMessage(ChatRole.User, "héllo <b>")]);

        await foreach (var _ in client.GetStreamingResponseAsync(messages))
        {
        }

        Assert.Equal(1, messages.Enumerations);
        Assert.Equal(2, bodies.Count);
        Assert.Equal(bodies[0], bodies[1]);
        Assert.Contains("h\\u00E9llo \\u003Cb\\u003E", bodies[0]);
        Assert.All(contentTypes, type => Assert.Equal("application/json; charset=utf-8", type));
    }

    [Fact]
    public async Task ChatCompletions_InvalidUtf8InAChunk_IsDecodedWithReplacementCharacters_AsBefore()
    {
        var body = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"a")
            .Concat(new byte[] { 0xFF })
            .Concat(Encoding.UTF8.GetBytes("b\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n"))
            .ToArray();
        using var client = Client((_, _) => Raw(body));

        var updates = await Collect(client);

        Assert.Equal("a\uFFFDb", string.Concat(updates.SelectMany(u => u.Contents).OfType<TextContent>().Select(t => t.Text)));
    }

    [Fact]
    public async Task ChatCompletions_MalformedChunk_KeepsItsErrorText()
    {
        using var client = Client((_, _) => Sse("{\"choices\":["));

        var ex = await Assert.ThrowsAsync<TurnFailureException>(() => Collect(client));

        Assert.StartsWith("SSE stream carried a malformed JSON chunk: ", ex.Message);
        Assert.Contains("LineNumber: 0", ex.Message);
    }

    [Fact]
    public async Task EveryUpdateOfAStream_CarriesTheOriginStamp()
    {
        using var client = Client((_, _) => Sse(
            """{"choices":[{"delta":{"reasoning_content":"think"}}]}""",
            """{"choices":[{"delta":{"content":"hi"}}]}""",
            """{"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":3}}"""));

        var updates = await Collect(client);

        Assert.True(updates.Count >= 3);
        Assert.All(updates, u => Assert.Equal(client.Origin, u.AdditionalProperties!["cn.origin"]));
        Assert.Single(updates.Select(u => u.MessageId).Distinct());
    }

    [Fact]
    public async Task CredentialStore_LockWait_IsMeasuredOnItsClock()
    {
        var folder = Directory.CreateTempSubdirectory("cn-store-clock-").FullName;
        try
        {
            var clock = new FakeClock();
            var store = new ChatGptCredentialStore(Path.Combine(folder, "auth.json"), clock);
            using (await store.AcquireLockAsync(TimeSpan.FromSeconds(5), CancellationToken.None))
            {
                var watch = Stopwatch.StartNew();
                var waiting = store.AcquireLockAsync(TimeSpan.FromHours(1), CancellationToken.None);
                await Task.Delay(200);
                Assert.False(waiting.IsCompleted);

                clock.Advance(TimeSpan.FromHours(2));
                var ex = await Assert.ThrowsAsync<ChatGptStoreException>(() => waiting);

                Assert.True(ex.LockBusy);
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static ChatCompletionsClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        int maxRetries = 3)
    {
        return new ChatCompletionsClient(new HttpClient(new Handler(send)), new Profile(ModelId: "m", Provider: new("https://p.example.com/v1")),
            maxRetries: maxRetries, initialBackoff: TimeSpan.Zero, disposeHttpClient: true);
    }

    private static ChatCompletionsClient Client(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> send, int maxRetries = 3)
    {
        return Client((request, ct) => Task.FromResult(send(request, ct)), maxRetries);
    }

    private static async Task<List<ChatResponseUpdate>> Collect(IChatClient client)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "go")])) updates.Add(update);

        return updates;
    }

    private static HttpResponseMessage Sse(params string[] chunks)
    {
        var body = new StringBuilder();
        foreach (var chunk in chunks) body.Append("data: ").Append(chunk).Append("\n\n");
        body.Append("data: [DONE]\n\n");

        return Raw(Encoding.UTF8.GetBytes(body.ToString()));
    }

    private static HttpResponseMessage Raw(byte[] body)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new("text/event-stream");

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static HttpResponseMessage Dropping()
    {
        var content = new StreamContent(new DroppingStream());
        content.Headers.ContentType = new("text/event-stream");

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return send(request, cancellationToken);
        }
    }

    /// <summary>A response body whose connection resets before any byte arrives.</summary>
    private sealed class DroppingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new IOException("connection reset before the first event");
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            throw new IOException("connection reset before the first event");
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Messages that count how often the client enumerates them.</summary>
    private sealed class CountingMessages(IReadOnlyList<ChatMessage> messages) : IEnumerable<ChatMessage>
    {
        public int Enumerations { get; private set; }

        public IEnumerator<ChatMessage> GetEnumerator()
        {
            Enumerations++;

            return messages.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
