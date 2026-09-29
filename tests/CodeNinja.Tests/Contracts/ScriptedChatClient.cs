using Microsoft.Extensions.AI;

namespace CodeNinja.Tests.Contracts;

public sealed class ScriptedChatClient : IChatClient
{
    public ChatClientMetadata Metadata { get; } = new("ScriptedChatClient");

    private readonly object _requestsLock = new();

    public List<List<ChatMessage>> RequestsReceived { get; } = new();

    public Func<IEnumerable<ChatMessage>, ChatOptions?, IAsyncEnumerable<ChatResponseUpdate>>? OnGetStreamingResponse { get; set; }

    public Func<IEnumerable<ChatMessage>, ChatOptions?, Task<ChatResponse>>? OnGetResponse { get; set; }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        lock (_requestsLock)
        {
            RequestsReceived.Add(new List<ChatMessage>(chatMessages));
        }

        if (OnGetStreamingResponse != null)
        {
            return OnGetStreamingResponse(chatMessages, options);
        }

        throw new InvalidOperationException("OnGetStreamingResponse is not configured on ScriptedChatClient.");
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        lock (_requestsLock)
        {
            RequestsReceived.Add(new List<ChatMessage>(chatMessages));
        }

        if (OnGetResponse != null)
        {
            return OnGetResponse(chatMessages, options);
        }

        throw new InvalidOperationException("OnGetResponse is not configured on ScriptedChatClient.");
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}
