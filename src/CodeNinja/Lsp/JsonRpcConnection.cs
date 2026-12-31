using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodeNinja.Lsp;

// JSON-RPC allows a null result, so only ErrorCode distinguishes a failure.
public readonly record struct JsonRpcReply(JsonElement? Result, int? ErrorCode = null, string? ErrorMessage = null)
{
    public static JsonRpcReply Error(int code, string message)
    {
        return new JsonRpcReply(null, code, message);
    }
}

// Callbacks run on the read loop, so blocking one also stalls replies to pending requests.
public sealed class JsonRpcConnection : IAsyncDisposable
{
    private static readonly TimeSpan _closeGrace = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _backgroundWriteTimeout = TimeSpan.FromSeconds(2);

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

    // The caller retains ownership of both streams.
    public JsonRpcConnection(Stream input, Stream output, Func<string, JsonElement, JsonRpcReply> onRequest, Action<string, JsonElement> onNotification)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _onRequest = onRequest ?? throw new ArgumentNullException(nameof(onRequest));
        _onNotification = onNotification ?? throw new ArgumentNullException(nameof(onNotification));
    }

    public Task Completion => _readLoop;

    public bool IsClosed => _closedReason is not null;

    // A second read loop would compete for the same frames.
    public void Start()
    {
        var token = _stop.Token;
        _readLoop = Task.Run(() => ReadLoopAsync(token), token);
    }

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
            // The peer may still be working, but the canceled caller shouldn't wait for the write.
            _ = CancelRequestAsync(id);

            throw;
        }
        finally
        {
            if (!_pending.TryRemove(id, out _) && !sent)
            {
                // Close may have faulted the reply before the write finished.
                _ = ObserveAsync(answer.Task);
            }
        }
    }

    public Task NotifyAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        var body = JsonSerializer.SerializeToUtf8Bytes(
            new JsonRpcNotificationEnvelope("2.0", method, parameters),
            LspJsonContext.Default.JsonRpcNotificationEnvelope);

        return WriteAsync(body, cancellationToken);
    }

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

    private async Task WriteAsync(byte[] body, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (_closedReason is { } reason)
            {
                throw new JsonRpcClosedException(reason);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // A pipe write can block synchronously or ignore cancellation. Keep it off the caller and read loop.
            var frame = Task.Run(() => WriteFrameAsync(body), _stop.Token);
            try
            {
                await WaitForFrameAsync(frame, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or TimeoutException)
            {
                // No subsequent frame may follow a partial one. Retire the connection before releasing the lock;
                // LspManager replaces it on the next call, killing the process even if the native write is stuck.
                Close("the connection failed while writing a frame");
                _ = _stop.CancelAsync();
                _ = ObserveAsync(frame);
                cancellationToken.ThrowIfCancellationRequested();
                throw new JsonRpcClosedException(_closedReason!);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WaitForFrameAsync(Task frame, CancellationToken cancellationToken)
    {
        // Replies to the peer and $/cancelRequest have no caller deadline of their own.
        if (cancellationToken == _stop.Token)
        {
            await frame.WaitAsync(_backgroundWriteTimeout, cancellationToken);
            return;
        }

        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        try
        {
            await frame.WaitAsync(bound.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Finish a healthy in-flight notification and let the caller commit its document state exactly once.
            await frame.WaitAsync(_closeGrace, _stop.Token);
        }
    }

    private async Task WriteFrameAsync(byte[] body)
    {
        var header = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"Content-Length: {body.Length}\r\n\r\n"));
        await _output.WriteAsync(header, _stop.Token);
        await _output.WriteAsync(body, _stop.Token);
        await _output.FlushAsync(_stop.Token);
    }

    private static async Task ObserveAsync(Task task) => await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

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
            // We consumed the full frame, so the next header is still aligned.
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
        var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var value)
            ? value
            : JsonRpcException.InternalError;
        var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";

        return new JsonRpcException(code, message);
    }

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

        // The read loop must keep draining the peer's output while the write waits.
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

    private sealed class FrameReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private int _count;
        private int _offset;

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
