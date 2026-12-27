using System.Text.Json;
using System.Threading.Channels;

namespace CodeNinja.Cli;

// One reader and one writer, even when tools in different sessions finish concurrently.
// A stalled editor must not block a tool callback (or hold the session lock after EOF).
internal sealed class AcpConnection(Stream input, Stream output, CancellationTokenSource lifetime)
{
    internal const int MaxFrame = 1024 * 1024;
    private const int MaxBacklog = 16 * 1024 * 1024;
    private readonly Channel<byte[]> _outgoing = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private int _queuedBytes;

    internal void Reply(AcpResponse response) => Send(JsonSerializer.SerializeToUtf8Bytes(response, AcpJsonContext.Default.AcpResponse));
    internal void Update(AcpSessionUpdate update) => Send(JsonSerializer.SerializeToUtf8Bytes(new AcpNotification(update), AcpJsonContext.Default.AcpNotification));

    private void Send(byte[] frame)
    {
        if (lifetime.IsCancellationRequested) return;
        if (Interlocked.Add(ref _queuedBytes, frame.Length) > MaxBacklog || !_outgoing.Writer.TryWrite(frame))
        {
            // CancelAsync marks the token synchronously but doesn't run arbitrary callbacks under a server lock.
            _ = lifetime.CancelAsync();
        }
    }

    internal async Task RunAsync(Action<ReadOnlyMemory<byte>> receive, CancellationToken cancellationToken)
    {
        var token = lifetime.Token;
        // Console pipes can block synchronously even in ReadAsync/WriteAsync. Keep them off
        // the dispatch thread; don't depend on cancellation interrupting a native pipe read.
        var writer = Task.Run(() => WriteAsync(token), token);
        var reader = Task.Run(() => ReadAsync(receive, token), token);
        try
        {
            await Task.WhenAny(reader, writer).WaitAsync(token);
            if (reader.IsCompleted) await reader;
        }
        finally
        {
            await lifetime.CancelAsync();
            _outgoing.Writer.TryComplete();
            // EOF is a disconnect, not a drain request. A native pipe write may ignore
            // cancellation; don't hold session locks waiting for the editor to read.
            try { await writer.WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (TimeoutException) when (!writer.IsFaulted) { }
        }
    }

    private async Task WriteAsync(CancellationToken cancellationToken)
    {
        ReadOnlyMemory<byte> newline = new byte[] { (byte)'\n' };
        await foreach (var frame in _outgoing.Reader.ReadAllAsync(cancellationToken))
        {
            // ReadAllAsync can still yield buffered frames after cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            await output.WriteAsync(frame, cancellationToken);
            await output.WriteAsync(newline, cancellationToken);
            await output.FlushAsync(cancellationToken);
            Interlocked.Add(ref _queuedBytes, -frame.Length);
        }
    }

    private async Task ReadAsync(Action<ReadOnlyMemory<byte>> receive, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var frame = new MemoryStream();
        var oversized = false;
        while (await input.ReadAsync(buffer, cancellationToken) is var length and > 0)
        {
            var start = 0;
            while (start < length)
            {
                var end = Array.IndexOf(buffer, (byte)'\n', start, length - start);
                var count = (end < 0 ? length : end) - start;
                oversized |= frame.Length + count > MaxFrame;
                if (!oversized) frame.Write(buffer, start, count);
                if (end < 0) break;
                cancellationToken.ThrowIfCancellationRequested();
                // Reject the whole frame, never dispatch a valid-looking suffix or an unterminated request at EOF.
                if (oversized) Reply(new(null, Error: new(-32600, "Request exceeds the 1 MiB frame limit.")));
                else receive(frame.GetBuffer().AsMemory(0, (int)frame.Length));
                frame.SetLength(0);
                oversized = false;
                start = end + 1;
            }
        }
    }

    internal static JsonDocument Parse(ReadOnlyMemory<byte> frame)
    {
        // JsonDocument delays decoding of string values. Reject invalid UTF-8 even in unused fields.
        if (!System.Text.Unicode.Utf8.IsValid(frame.Span)) throw new JsonException();
        return JsonDocument.Parse(frame, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
    }
}
