using System.Net.ServerSentEvents;

namespace CodeNinja.Providers;

// OpenAsync already advanced the enumerator to check for a retryable first event.
internal sealed class SseAttempt(HttpResponseMessage response, string messageId, string? secret) : IAsyncDisposable
{
    private IAsyncEnumerator<SseItem<SseEvent>>? _events;
    private Stream? _stream;

    public string MessageId { get; } = messageId;

    // A server error can echo the credential used for this particular attempt.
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
