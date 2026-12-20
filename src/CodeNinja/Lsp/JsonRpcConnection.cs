using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Lsp;

/// <summary>Our answer to a request the peer sent: a result (null is a valid result), or an error code and message.</summary>
public readonly record struct JsonRpcReply(JsonElement? Result, int? ErrorCode = null, string? ErrorMessage = null)
{
    public static JsonRpcReply Error(int code, string message)
    {
        return new JsonRpcReply(null, code, message);
    }
}

/// <summary>
///     JSON-RPC 2.0 with LSP's <c>Content-Length</c> framing over a stream pair. Requests run concurrently and are matched
///     to their answers by id; a request the peer sends is answered from <c>onRequest</c>, and a notification goes to
///     <c>onNotification</c>, both on the read loop. Canceling a request sends <c>$/cancelRequest</c> for it. When the read
///     loop ends (end of stream, a broken frame or <see cref="DisposeAsync" />), every pending request fails with a
///     <see cref="JsonRpcClosedException" />. The streams stay owned by the caller.
/// </summary>
public sealed class JsonRpcConnection : IAsyncDisposable
{
    private static readonly TimeSpan _closeGrace = TimeSpan.FromMilliseconds(500);

    private readonly Stream _input;
    private readonly Action<string, JsonElement> _onNotification;
    private readonly Func<string, JsonElement, JsonRpcReply> _onRequest;
    private readonly Stream _output;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private volatile string? _closedReason;
    private int _disposed;
    private long _nextId;
    private Task _readLoop = Task.CompletedTask;

    /// <param name="input">The stream the peer writes to (its stdout).</param>
    /// <param name="output">The stream the peer reads (its stdin).</param>
    /// <param name="onRequest">Answers a request the peer sent; an exception becomes an internal-error answer.</param>
    /// <param name="onNotification">Receives a notification the peer sent; an exception is ignored.</param>
    public JsonRpcConnection(Stream input, Stream output, Func<string, JsonElement, JsonRpcReply> onRequest, Action<string, JsonElement> onNotification)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _onRequest = onRequest ?? throw new ArgumentNullException(nameof(onRequest));
        _onNotification = onNotification ?? throw new ArgumentNullException(nameof(onNotification));
    }

    /// <summary>Completes when the read loop has ended; it never faults.</summary>
    public Task Completion => _readLoop;

    /// <summary>Whether the read loop has ended, so no answer can come any more.</summary>
    public bool IsClosed => _closedReason is not null;

    /// <summary>Starts the read loop; call it once.</summary>
    public void Start()
    {
        var token = _stop.Token;
        _readLoop = Task.Run(() => ReadLoopAsync(token), token);
    }

    /// <summary>Sends a request and waits for its answer: the <c>result</c> (default when the answer has none).</summary>
    /// <exception cref="JsonRpcException">The peer answered with an error.</exception>
    /// <exception cref="JsonRpcClosedException">The connection closed first.</exception>
    /// <exception cref="OperationCanceledException">
    ///     <paramref name="cancellationToken" /> was canceled; <c>$/cancelRequest</c> was sent for a request already written.
    /// </exception>
    public async Task<JsonElement> RequestAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        cancellationToken.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        var sent = false;
        try
        {
            if (_closedReason is { } reason)
            {
                throw new JsonRpcClosedException(reason);
            }

            var body = JsonSerializer.SerializeToUtf8Bytes(
                new JsonRpcRequestEnvelope("2.0", id, method, parameters),
                LspJsonContext.Default.JsonRpcRequestEnvelope);

            await WriteAsync(body, cancellationToken);
            sent = true;

            return await answer.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && sent && _pending.TryRemove(id, out _))
        {
            // The peer may still be working on it; tell it to stop. The send is not awaited by the canceled caller.
            _ = CancelRequestAsync(id);

            throw;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a notification.</summary>
    /// <exception cref="JsonRpcClosedException">The connection is closed.</exception>
    public Task NotifyAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new JsonRpcNotificationEnvelope("2.0", method, parameters),
            LspJsonContext.Default.JsonRpcNotificationEnvelope);

        return WriteAsync(body, cancellationToken);
    }

    /// <summary>Stops the read loop (waiting for it briefly) and fails every pending request. The streams are not closed.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync();
        try
        {
            await _readLoop.WaitAsync(_closeGrace);
        }
        catch (TimeoutException)
        {
            // A read that ignores cancellation ends when the caller closes the stream (the process exits).
        }

        Close("the connection was closed");
    }

    private async Task CancelRequestAsync(long id)
    {
        try
        {
            var cancelParams = JsonSerializer.SerializeToElement(new LspCancelParams(id), LspJsonContext.Default.LspCancelParams);
            await NotifyAsync("$/cancelRequest", cancelParams, _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The peer is gone or the connection is closing; there is nothing left to cancel.
        }
    }

    /// <summary>
    ///     Writes one frame. Only the wait for the write lock observes <paramref name="cancellationToken" />: a frame that has
    ///     started is always written whole, so a canceled caller never leaves a torn frame on the stream.
    /// </summary>
    private async Task WriteAsync(byte[] body, CancellationToken cancellationToken)
    {
        var header = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"Content-Length: {body.Length}\r\n\r\n"));
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (_closedReason is { } reason)
            {
                throw new JsonRpcClosedException(reason);
            }

            await _output.WriteAsync(header, _stop.Token);
            await _output.WriteAsync(body, _stop.Token);
            await _output.FlushAsync(_stop.Token);
        }
        catch (Exception ex) when ((ex is IOException && ex is not JsonRpcClosedException) || ex is ObjectDisposedException ||
                                   (ex is OperationCanceledException && _stop.IsCancellationRequested))
        {
            throw new JsonRpcClosedException(_closedReason ?? "the connection was closed");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        var reason = "the peer closed the connection";
        var reader = new FrameReader(_input);
        try
        {
            while (await reader.ReadFrameAsync(cancellationToken) is { } body)
            {
                Dispatch(body);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            reason = "the connection was closed";
        }
        catch (Exception ex)
        {
            reason = $"the connection failed: {ex.Message}";
        }
        finally
        {
            Close(reason);
        }
    }

    private void Close(string reason)
    {
        _closedReason ??= reason;
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var answer))
            {
                answer.TrySetException(new JsonRpcClosedException(_closedReason));
            }
        }
    }

    private void Dispatch(byte[] body)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            // The frame was read whole, so the stream is still in step; a body that is not JSON is skipped.
            return;
        }

        using var _ = document;
        var root = document.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var hasId = root.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String;
        if (root.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String)
        {
            Receive(root, methodElement.GetString()!, hasId, id);
        }
        else if (hasId && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number) && _pending.TryRemove(number, out var answer))
        {
            Complete(answer, root);
        }
    }

    /// <summary>Handles a request (when it has an id) or a notification from the peer.</summary>
    private void Receive(JsonElement root, string method, bool hasId, JsonElement id)
    {
        var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;
        if (hasId)
        {
            Answer(id.Clone(), method, parameters);

            return;
        }

        try
        {
            _onNotification(method, parameters);
        }
        catch (Exception)
        {
            // A notification handler failing must not stop the connection.
        }
    }

    /// <summary>Completes one of our requests with the peer's answer: its error, else its result.</summary>
    private static void Complete(TaskCompletionSource<JsonElement> answer, JsonElement root)
    {
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            answer.TrySetException(ErrorOf(error));
        }
        else
        {
            answer.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
        }
    }

    private static JsonRpcException ErrorOf(JsonElement error)
    {
        var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var value) ? value : JsonRpcException.InternalError;
        var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";

        return new JsonRpcException(code, message);
    }

    /// <summary>Answers a request from the peer. The write is not awaited: the read loop must keep draining the peer's output.</summary>
    private void Answer(JsonElement id, string method, JsonElement parameters)
    {
        byte[] body;
        try
        {
            var reply = _onRequest(method, parameters);
            JsonRpcResponseEnvelope envelope = reply.ErrorCode is { } code
                ? new JsonRpcErrorResponse("2.0", id, new JsonRpcErrorBody(code, reply.ErrorMessage ?? ""))
                : new JsonRpcSuccessResponse("2.0", id, reply.Result);
            body = JsonSerializer.SerializeToUtf8Bytes(envelope, LspJsonContext.Default.JsonRpcResponseEnvelope);
        }
        catch (Exception ex)
        {
            body = SerializeErrorReply(id, JsonRpcException.InternalError, ex.Message);
        }

        _ = AnswerAsync(body);
    }

    private static byte[] SerializeErrorReply(JsonElement id, int code, string message)
    {
        try
        {
            JsonRpcResponseEnvelope envelope = new JsonRpcErrorResponse("2.0", id, new JsonRpcErrorBody(code, message));
            return JsonSerializer.SerializeToUtf8Bytes(envelope, LspJsonContext.Default.JsonRpcResponseEnvelope);
        }
        catch (Exception)
        {
            JsonRpcResponseEnvelope envelope = new JsonRpcErrorResponse("2.0", id, new JsonRpcErrorBody(JsonRpcException.InternalError, "Internal error"));
            return JsonSerializer.SerializeToUtf8Bytes(envelope, LspJsonContext.Default.JsonRpcResponseEnvelope);
        }
    }

    private async Task AnswerAsync(byte[] body)
    {
        try
        {
            await WriteAsync(body, _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The peer is gone; its request needs no answer any more.
        }
    }

    /// <summary>Reads <c>Content-Length</c> frames: header lines up to an empty line, then exactly that many body bytes.</summary>
    private sealed class FrameReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _count;
        private int _offset;

        /// <returns>The frame body; null at the end of the stream between frames.</returns>
        public async Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken)
        {
            if (await ReadHeadersAsync(cancellationToken) is not { } length)
            {
                return null;
            }

            var body = new byte[length];
            var filled = Math.Min(_count - _offset, body.Length);
            Buffer.BlockCopy(_buffer, _offset, body, 0, filled);
            _offset += filled;
            if (filled < body.Length)
            {
                await stream.ReadExactlyAsync(body.AsMemory(filled), cancellationToken);
            }

            return body;
        }

        /// <summary>
        ///     Reads header lines through the empty line that ends them; an empty line before any <c>Content-Length</c> is
        ///     skipped.
        /// </summary>
        /// <returns>The frame's <c>Content-Length</c>; null at the end of the stream between frames.</returns>
        private async Task<int?> ReadHeadersAsync(CancellationToken cancellationToken)
        {
            var line = await ReadHeaderLineAsync(cancellationToken);
            if (line is null)
            {
                return null;
            }

            int? length = null;
            while (line.Length > 0 || length is null)
            {
                if (ContentLength(line) is { } parsed)
                {
                    length = parsed;
                }

                line = await ReadHeaderLineAsync(cancellationToken) ?? throw new EndOfStreamException("the stream ended inside a frame header");
            }

            return length;
        }

        /// <returns>The value of a <c>Content-Length</c> header line; null for any other line.</returns>
        private static int? ContentLength(string line)
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!int.TryParse(line[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                throw new FormatException($"invalid Content-Length header: {line}");
            }

            return parsed;
        }

        /// <returns>The line without its CR LF; null at the end of the stream with no partial line.</returns>
        private async Task<string?> ReadHeaderLineAsync(CancellationToken cancellationToken)
        {
            var line = new List<byte>();
            while (await NextByteAsync(cancellationToken) is { } b)
            {
                if (b == (byte)'\n')
                {
                    return Encoding.ASCII.GetString(line.ToArray()).TrimEnd('\r');
                }

                line.Add(b);
                if (line.Count > 8192)
                {
                    throw new FormatException("frame header line too long");
                }
            }

            if (line.Count == 0)
            {
                return null;
            }

            throw new EndOfStreamException("the stream ended inside a frame header");
        }

        /// <returns>The next byte, refilling the buffer when it is used up; null at the end of the stream.</returns>
        private async ValueTask<byte?> NextByteAsync(CancellationToken cancellationToken)
        {
            if (_offset == _count)
            {
                _offset = 0;
                _count = await stream.ReadAsync(_buffer, cancellationToken);
                if (_count == 0)
                {
                    return null;
                }
            }

            return _buffer[_offset++];
        }
    }
}
