using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeNinja.Exceptions;
using CodeNinja.Lsp;

namespace CodeNinja.Tests.Lsp;

/// <summary>The JSON-RPC transport over in-process pipes, with the test playing the peer.</summary>
public sealed class JsonRpcConnectionTests : IAsyncDisposable
{
    private readonly AnonymousPipeServerStream _toConnection = new(PipeDirection.Out);
    private readonly AnonymousPipeServerStream _fromConnection = new(PipeDirection.In);
    private readonly AnonymousPipeClientStream _connectionInput;
    private readonly AnonymousPipeClientStream _connectionOutput;
    private readonly List<(string Method, JsonElement Params)> _notifications = [];
    private readonly JsonRpcConnection _connection;

    public JsonRpcConnectionTests()
    {
        _connectionInput = new AnonymousPipeClientStream(PipeDirection.In, _toConnection.ClientSafePipeHandle);
        _connectionOutput = new AnonymousPipeClientStream(PipeDirection.Out, _fromConnection.ClientSafePipeHandle);
        _connection = new JsonRpcConnection(_connectionInput, _connectionOutput,
            (method, _) => method switch
            {
                "known" => new JsonRpcReply(JsonElement.Parse("""{"ok":true}"""u8)),
                "undefined-result" => new JsonRpcReply(default(JsonElement)),
                "disposed-result" => DisposedElementReply(),
                _ => JsonRpcReply.Error(-32601, "nope")
            },
            (method, parameters) => { lock (_notifications) _notifications.Add((method, parameters)); });
        _connection.Start();
    }

    private static JsonRpcReply DisposedElementReply()
    {
        JsonElement disposed;
        using (var doc = JsonDocument.Parse("""{"stale":true}"""))
        {
            disposed = doc.RootElement;
        }

        return new JsonRpcReply(disposed);
    }

    public async ValueTask DisposeAsync()
    {
        _toConnection.Dispose();
        await _connection.DisposeAsync();
        _connectionInput.Dispose();
        _connectionOutput.Dispose();
        _fromConnection.Dispose();
    }

    private async Task SendAsync(string json)
    {
        await SendRawAsync(Frame(json));
    }

    private static byte[] Frame(string json)
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        return [.. Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\nContent-Type: application/vscode-jsonrpc; charset=utf-8\r\n\r\n"), .. body];
    }

    private async Task SendRawAsync(byte[] bytes)
    {
        await _toConnection.WriteAsync(bytes);
        await _toConnection.FlushAsync();
    }

    private string[] NotificationMethods()
    {
        lock (_notifications) return _notifications.Select(n => n.Method).ToArray();
    }

    private async Task<JsonElement> ReceiveAsync()
    {
        var header = new List<byte>();
        while (!header.AsEnumerable().Reverse().Take(4).SequenceEqual("\n\r\n\r"u8.ToArray()))
        {
            int b = _fromConnection.ReadByte();
            Assert.NotEqual(-1, b);
            header.Add((byte)b);
        }
        string text = Encoding.ASCII.GetString(header.ToArray());
        int length = int.Parse(text.Split(':')[1].Trim());
        byte[] body = new byte[length];
        await _fromConnection.ReadExactlyAsync(body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [Fact]
    public async Task ConcurrentRequests_AreMatchedToTheirAnswersById()
    {
        var first = _connection.RequestAsync("a", JsonElement.Parse("""{"n":1}"""u8), CancellationToken.None);
        var firstSent = await ReceiveAsync();
        var second = _connection.RequestAsync("b", null, CancellationToken.None);
        var secondSent = await ReceiveAsync();

        Assert.Equal("a", firstSent.GetProperty("method").GetString());
        Assert.Equal(1, firstSent.GetProperty("params").GetProperty("n").GetInt32());
        Assert.False(secondSent.TryGetProperty("params", out _));

        // Answered out of order, with a notification in between.
        await SendAsync($$"""{"jsonrpc":"2.0","id":{{secondSent.GetProperty("id").GetInt64()}},"result":"second"}""");
        await SendAsync("""{"jsonrpc":"2.0","method":"$/progress","params":{"token":1}}""");
        await SendAsync($$$"""{"jsonrpc":"2.0","id":{{{firstSent.GetProperty("id").GetInt64()}}},"result":{"x":1}}""");

        Assert.Equal(1, (await first).GetProperty("x").GetInt32());
        Assert.Equal("second", (await second).GetString());
        lock (_notifications) Assert.Equal("$/progress", Assert.Single(_notifications).Method);
    }

    [Fact]
    public async Task AnErrorAnswer_ThrowsItsCodeAndMessage()
    {
        var request = _connection.RequestAsync("a", null, CancellationToken.None);
        long id = (await ReceiveAsync()).GetProperty("id").GetInt64();
        await SendAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32801,"message":"content modified"}}""");

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => request);
        Assert.Equal(JsonRpcException.ContentModified, error.Code);
        Assert.Equal("content modified", error.Message);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"unavailable\"")]
    public async Task NonNumericErrorCode_FailsOnlyTheMatchingRequest(string code)
    {
        var request = _connection.RequestAsync("a", null, CancellationToken.None);
        var id = (await ReceiveAsync()).GetProperty("id").GetInt64();
        await SendAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":{{{code}}},"message":"not ready"}}""");

        var error = await Assert.ThrowsAsync<JsonRpcException>(() => request.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(JsonRpcException.InternalError, error.Code);
        Assert.Equal("not ready", error.Message);
        Assert.False(_connection.IsClosed);
    }

    [Fact]
    public async Task PeerRequests_AreAnsweredWithTheirOwnId()
    {
        await SendAsync("""{"jsonrpc":"2.0","id":"s1","method":"known","params":{}}""");
        var known = await ReceiveAsync();
        await SendAsync("""{"jsonrpc":"2.0","id":7,"method":"unknown"}""");
        var unknown = await ReceiveAsync();

        Assert.Equal("s1", known.GetProperty("id").GetString());
        Assert.True(known.GetProperty("result").GetProperty("ok").GetBoolean());
        Assert.Equal(7, unknown.GetProperty("id").GetInt32());
        Assert.Equal(-32601, unknown.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData("18446744073709551615")]
    [InlineData("99999999999999999999999")]
    [InlineData("1.5")]
    public async Task PeerRequests_WithNumericIdsOutsideInt64_PreserveOpaqueNumericIdToken(string rawId)
    {
        await SendAsync($$$"""{"jsonrpc":"2.0","id":{{{rawId}}},"method":"known","params":{}}""");
        var reply = await ReceiveAsync();

        var id = reply.GetProperty("id");
        Assert.Equal(JsonValueKind.Number, id.ValueKind);
        Assert.Equal(rawId, id.GetRawText());
        Assert.True(reply.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Theory]
    [InlineData("undefined-result")]
    [InlineData("disposed-result")]
    public async Task MalformedHandlerReply_ReturnsInternalErrorWithoutClosingConnection(string method)
    {
        await SendAsync($$$"""{"jsonrpc":"2.0","id":18446744073709551615,"method":"{{{method}}}","params":{}}""");
        var errorReply = await ReceiveAsync();

        Assert.Equal(JsonValueKind.Number, errorReply.GetProperty("id").ValueKind);
        Assert.Equal("18446744073709551615", errorReply.GetProperty("id").GetRawText());
        Assert.Equal(JsonRpcException.InternalError, errorReply.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(_connection.IsClosed);

        // Subsequent requests on the same connection still succeed.
        await SendAsync("""{"jsonrpc":"2.0","id":"after","method":"known","params":{}}""");
        var followUp = await ReceiveAsync();
        Assert.Equal("after", followUp.GetProperty("id").GetString());
        Assert.True(followUp.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Canceling_SendsCancelRequestForTheId()
    {
        using var cancel = new CancellationTokenSource();
        var request = _connection.RequestAsync("slow", null, cancel.Token);
        long id = (await ReceiveAsync()).GetProperty("id").GetInt64();

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        var notice = await ReceiveAsync();
        Assert.Equal("$/cancelRequest", notice.GetProperty("method").GetString());
        Assert.Equal(id, notice.GetProperty("params").GetProperty("id").GetInt64());
        Assert.False(notice.TryGetProperty("id", out _));
    }

    private sealed class StalledBodyStream : MemoryStream
    {
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            if (++Attempts != 2) return ValueTask.CompletedTask;

            Blocked.TrySetResult();
            return new ValueTask(Release.Task); // Simulate a body write that ignores cancellation.
        }
    }

    [Fact]
    public async Task StalledBody_CancelingTheWriterDoesNotLetAQueuedFrameUseTheBrokenStream()
    {
        using var output = new StalledBodyStream();
        await using var rpc = new JsonRpcConnection(Stream.Null, output, (_, _) => default, (_, _) => { });
        using var cancel = new CancellationTokenSource();
        var bound = TimeSpan.FromSeconds(5);
        try
        {
            var stalled = rpc.RequestAsync("first", null, cancel.Token);
            await output.Blocked.Task.WaitAsync(bound);
            var queued = rpc.NotifyAsync("second", null, CancellationToken.None);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stalled.WaitAsync(bound));
            await Assert.ThrowsAsync<JsonRpcClosedException>(() => queued.WaitAsync(bound));
            Assert.True(rpc.IsClosed);
            Assert.Equal(2, output.Attempts);
        }
        finally
        {
            output.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task CancelingAQueuedWriterLeavesTheCurrentFrameAndTheNextOneIntact()
    {
        using var output = new StalledBodyStream();
        await using var rpc = new JsonRpcConnection(Stream.Null, output, (_, _) => default, (_, _) => { });
        using var cancel = new CancellationTokenSource();
        var bound = TimeSpan.FromSeconds(5);
        var first = rpc.NotifyAsync("first", null, CancellationToken.None);
        try
        {
            await output.Blocked.Task.WaitAsync(bound);
            var queued = rpc.NotifyAsync("second", null, cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(bound));
            Assert.False(rpc.IsClosed);
        }
        finally
        {
            output.Release.TrySetResult();
        }

        await first.WaitAsync(bound);
        await rpc.NotifyAsync("third", null, CancellationToken.None).WaitAsync(bound);
        string Body(string name) => $$"""{"jsonrpc":"2.0","method":"{{name}}"}""";
        string Message(string name) => $"Content-Length: {Body(name).Length}\r\n\r\n{Body(name)}";
        Assert.Equal(Message("first") + Message("third"), Encoding.ASCII.GetString(output.ToArray()));
    }

    [Fact]
    public async Task TheStreamEnding_FailsPendingAndLaterRequests()
    {
        var request = _connection.RequestAsync("a", null, CancellationToken.None);
        await ReceiveAsync();

        _toConnection.Dispose();

        await Assert.ThrowsAsync<JsonRpcClosedException>(() => request);
        await _connection.Completion;
        Assert.True(_connection.IsClosed);
        await Assert.ThrowsAsync<JsonRpcClosedException>(() => _connection.RequestAsync("b", null, CancellationToken.None));
    }

    [Fact]
    public async Task ABodyThatIsNotJson_IsSkipped()
    {
        await SendAsync("not json");
        await SendAsync("""{"jsonrpc":"2.0","method":"after"}""");

        await LspTestWait.ForAsync(() => { lock (_notifications) return _notifications.Count == 1; });
        Assert.False(_connection.IsClosed);
    }

    [Fact]
    public async Task ABodyLargerThanTheReadBuffer_ArrivesWhole()
    {
        string text = new('x', 100_000);
        await SendAsync($$$"""{"jsonrpc":"2.0","method":"big","params":{"text":"{{{text}}}"}}""");

        await LspTestWait.ForAsync(() => NotificationMethods().Length == 1);
        lock (_notifications) Assert.Equal(text, _notifications[0].Params.GetProperty("text").GetString());
    }

    [Fact]
    public async Task SeveralFramesInOneRead_AreEachDispatched()
    {
        await SendRawAsync([.. Frame("""{"jsonrpc":"2.0","method":"one"}"""), .. Frame("""{"jsonrpc":"2.0","method":"two"}"""), .. Frame("""{"jsonrpc":"2.0","method":"three"}""")]);

        await LspTestWait.ForAsync(() => NotificationMethods().Length == 3);
        Assert.Equal(["one", "two", "three"], NotificationMethods());
    }

    [Fact]
    public async Task AFrameSplitMidHeaderAndMidBody_IsReassembled()
    {
        byte[] frame = Frame("""{"jsonrpc":"2.0","method":"split","params":{"n":1}}""");
        int header = Encoding.ASCII.GetString(frame).IndexOf("\r\n\r\n", StringComparison.Ordinal);
        foreach (var (start, end) in new[] { (0, 7), (7, header + 2), (header + 2, header + 10), (header + 10, frame.Length) })
        {
            await SendRawAsync(frame[start..end]);
            await Task.Delay(30);
        }

        await LspTestWait.ForAsync(() => NotificationMethods().Length == 1);
        Assert.Equal("split", NotificationMethods()[0]);
    }

    [Fact]
    public async Task AHeaderBlockWithoutContentLength_IsSkipped_AndTheNextFrameStillArrives()
    {
        await SendRawAsync([.. Encoding.ASCII.GetBytes("Content-Type: application/vscode-jsonrpc\r\n\r\n"), .. Frame("""{"jsonrpc":"2.0","method":"after"}""")]);

        await LspTestWait.ForAsync(() => NotificationMethods().Length == 1);
        Assert.Equal("after", NotificationMethods()[0]);
        Assert.False(_connection.IsClosed);
    }

    [Fact]
    public async Task TheStreamEndingMidBody_FailsPendingRequests()
    {
        var request = _connection.RequestAsync("a", null, CancellationToken.None);
        await ReceiveAsync();

        await SendRawAsync(Encoding.ASCII.GetBytes("Content-Length: 100\r\n\r\n{\"jsonrpc\":\"2.0\""));
        _toConnection.Dispose();

        await Assert.ThrowsAsync<JsonRpcClosedException>(() => request);
        Assert.True(_connection.IsClosed);
    }
}
