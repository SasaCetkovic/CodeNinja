using System.Net.ServerSentEvents;

namespace CodeNinja.Providers;

/// <summary>
///     One sent request whose response headers arrived: the response, its SSE events and the attempt's id. The shared
///     retry loop (<see cref="ProtocolClientSupport.OpenAsync" />) reads the first event through
///     <see cref="ReadFirstEventAsync" /> before it hands the stream over to the protocol client.
/// </summary>
internal sealed class SseAttempt(HttpResponseMessage response, string messageId, string? secret) : IAsyncDisposable
{
    private IAsyncEnumerator<SseItem<SseEvent>>? _events;
    private Stream? _stream;

    public string MessageId { get; } = messageId;

    /// <summary>The credential the request was signed with; it is cut out of every server-provided error text.</summary>
    public string? Secret { get; } = secret;

    public bool HasFirstEvent { get; private set; }

    public IAsyncEnumerator<SseItem<SseEvent>> Events =>
        _events ?? throw new InvalidOperationException("The stream has not been opened.");

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_events != null)
            {
                await _events.DisposeAsync();
            }
        }
        finally
        {
            try
            {
                if (_stream != null)
                {
                    await _stream.DisposeAsync();
                }
            }
            finally
            {
                response.Dispose();
            }
        }
    }

    public async Task ReadFirstEventAsync(CancellationToken cancellationToken)
    {
        _stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        _events = SseParser.Create(_stream, SseEvent.Parse).EnumerateAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        HasFirstEvent = await _events.MoveNextAsync();
    }
}
