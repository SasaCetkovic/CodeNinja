using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     What the protocol clients (<see cref="ChatCompletionsClient" />, <see cref="ResponsesClient" /> and
///     <see cref="AnthropicMessagesClient" />) share: their identity and metadata, the request that is retried only
///     before its first SSE event (<see cref="ProtocolClientSupport.OpenAsync" />), the stream driver and the collected
///     non-streaming response. A protocol supplies its request body and headers, its retryable statuses and first
///     events, and its event reader (<see cref="ProtocolStreamState" />). The driver keeps the protocol-client contract:
///     text and reasoning stream as they arrive, the opaque reasoning, the complete tool calls (with ids unique in the
///     session) and the usage follow the terminal signal in that order, every update of one attempt carries its
///     <c>MessageId</c> and the origin stamp, and a stream that breaks after its first event, or ends without its terminal
///     signal, fails the turn.
/// </summary>
public abstract class ProtocolChatClient : IChatClient
{
    private readonly bool _disposeHttpClient;
    private readonly TimeSpan _initialBackoff;
    private readonly int _maxRetries;
    private readonly string _originProvider;

    /// <param name="httpClient">The transport; disposed with the client when <paramref name="disposeHttpClient" /> is set.</param>
    /// <param name="profile">The profile the client is built for.</param>
    /// <param name="provider">The provider name; resolved from the profile when null.</param>
    /// <param name="maxRetries">Retries before the first SSE event; a negative value means 3.</param>
    /// <param name="initialBackoff">The first retry's wait, doubled for each further one; 50 ms by default.</param>
    /// <param name="sessionCallIds">The session's tool-call ids, so a reused id is replaced by a new one.</param>
    private protected ProtocolChatClient(
        HttpClient httpClient,
        Profile profile,
        string? provider,
        int maxRetries,
        TimeSpan? initialBackoff,
        ISet<string>? sessionCallIds,
        bool disposeHttpClient)
    {
        HttpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        SelectedEffort = profile.EffectiveEffort;
        Provider = ProtocolClientSupport.ResolveProvider(profile, provider);
        _originProvider = ProtocolClientSupport.ResolveOriginProvider(profile, Provider);
        ModelId = profile.Model ?? "default";
        Protocol = ProtocolClientSupport.ProtocolOf(profile);
        _maxRetries = maxRetries >= 0 ? maxRetries : 3;
        _initialBackoff = initialBackoff ?? TimeSpan.FromMilliseconds(50);
        SessionCallIds = sessionCallIds ?? new HashSet<string>(StringComparer.Ordinal);
        _disposeHttpClient = disposeHttpClient;
    }

    public ChatClientMetadata Metadata { get; private protected init; } = new();

    private protected string Provider { get; }

    private protected string ModelId { get; }

    private protected string Protocol { get; }

    private protected ISet<string> SessionCallIds { get; }

    /// <summary>
    ///     The origin <c>&lt;provider&gt;|&lt;model&gt;|&lt;protocol&gt;</c> this client stamps on its updates when the
    ///     request names no other model.
    /// </summary>
    private string Origin => ProtocolClientSupport.Origin(_originProvider, ModelId, Protocol);

    private protected HttpClient HttpClient { get; }

    private protected Profile Profile { get; }

    /// <summary>Read once per request body. A live selection keeps the transport and prompt-cache identity.</summary>
    internal string? SelectedEffort
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value);
    }

    /// <summary>The top-level request field an extra can replace, including any nested effort.</summary>
    private protected abstract string EffortField { get; }

    internal string? EffortOverrideExtra => ProtocolClientSupport.BodyExtras(Profile).Any(extra => extra.Key == EffortField) ? EffortField : null;

    /// <summary>The origin provider part, which a <c>custom</c> provider extends with its endpoint's hash.</summary>
    private protected string OriginProvider => _originProvider;

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);

        var effectiveModelId = options?.ModelId ?? ModelId;
        var origin = ProtocolClientSupport.Origin(_originProvider, effectiveModelId, Protocol);

        // Built once: every attempt sends the same bytes.
        var body = BuildRequestBody(chatMessages, options, effectiveModelId, origin);

        var request = new SseRequest(
            HttpClient,
            ct => PrepareRequestAsync(body, ct),
            IsTransient,
            FailureHint,
            _maxRetries,
            _initialBackoff,
            IsTransientFirstEvent: IsTransientFirstEvent);
        await using var attempt = await ProtocolClientSupport.OpenAsync(request, cancellationToken);
        var state = CreateStreamState(attempt.Secret);

        // One stamp per stream: every update of the attempt carries the same origin.
        var stamp = new AdditionalPropertiesDictionary { [ProtocolClientSupport.OriginKey] = origin };

        ChatResponseUpdate Update(List<AIContent>? contents, ChatFinishReason? finishReason = null)
        {
            return new ChatResponseUpdate
            {
                Contents = contents ?? [],
                Role = ChatRole.Assistant,
                MessageId = attempt.MessageId,
                ModelId = effectiveModelId,
                FinishReason = finishReason,
                AdditionalProperties = stamp
            };
        }

        var hasEvent = attempt.HasFirstEvent;
        while (hasEvent)
        {
            // Text and reasoning go out as they arrive; a step that stops (a terminal event) ends the read.
            var step = ReadStep(attempt, state);
            if (step.Contents is { Count: > 0 } || step.FinishReason != null)
            {
                yield return Update(step.Contents, step.FinishReason);
            }

            if (step.Stop)
            {
                break;
            }

            hasEvent = await MoveNextAsync(attempt, state);
        }

        // A clean end without the terminal signal is a truncated response; never commit it.
        if (!state.Terminal)
        {
            throw new TurnFailureException(state.UnterminatedMessage);
        }

        foreach (var contents in TrailingContents(state))
        {
            yield return Update(contents);
        }
    }

    /// <summary>The step of the attempt's current event, which is disposed once read.</summary>
    private static StreamStep ReadStep(SseAttempt attempt, ProtocolStreamState state)
    {
        using var item = attempt.Events.Current.Data;

        return state.Handle(item);
    }

    /// <summary>
    ///     Moves to the attempt's next event; false at the end. A break after the terminal signal ends the read too; a break
    ///     before it fails the turn.
    /// </summary>
    private static async ValueTask<bool> MoveNextAsync(SseAttempt attempt, ProtocolStreamState state)
    {
        try
        {
            return await attempt.Events.MoveNextAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A break once the terminal signal arrived (a chat-completions finish_reason) ends a complete response.
            if (state.Terminal)
            {
                return false;
            }

            throw new TurnFailureException("SSE stream interrupted after first event was received.", ex);
        }
    }

    /// <summary>
    ///     What follows the terminal signal, one update each and in this order: the protected reasoning, the complete tool
    ///     calls and the usage. Read lazily, so each part is taken only once the update before it has been consumed.
    /// </summary>
    private IEnumerable<List<AIContent>> TrailingContents(ProtocolStreamState state)
    {
        // The loop keeps one protected string per assistant message, so all of it goes in one update.
        if (state.ProtectedReasoning is { } protectedReasoning)
        {
            yield return [new TextReasoningContent(string.Empty) { ProtectedData = protectedReasoning }];
        }

        // Tool calls only now, as complete FunctionCallContent items with ids unique in the session.
        if (state.Calls.HasCalls)
        {
            var calls = state.Calls.GetFunctionCalls(SessionCallIds);
            if (calls.Count > 0)
            {
                yield return calls.Cast<AIContent>().ToList();
            }
        }

        // Token usage last, as MEAI UsageContent; nothing above the client sees the wire field names.
        if (state.Usage is { } usage)
        {
            yield return [new UsageContent(usage)];
        }
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);

        var effectiveModelId = options?.ModelId ?? ModelId;
        var origin = ProtocolClientSupport.Origin(_originProvider, effectiveModelId, Protocol);

        return await ProtocolClientSupport.CollectAsync(GetStreamingResponseAsync(chatMessages, options, cancellationToken), effectiveModelId, origin);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceType == GetType() || serviceType == typeof(IChatClient))
        {
            return this;
        }

        if (serviceType == typeof(ChatClientMetadata))
        {
            return Metadata;
        }

        if (serviceType == typeof(HttpClient))
        {
            return HttpClient;
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposeHttpClient)
        {
            HttpClient.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>The request body, serialized once per request.</summary>
    private protected abstract byte[] BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin);

    /// <summary>One attempt's request around <paramref name="body" />, and the credential it is signed with.</summary>
    private protected abstract ValueTask<PreparedRequest> PrepareRequestAsync(byte[] body, CancellationToken cancellationToken);

    /// <summary>Whether a response with <paramref name="statusCode" /> is retried before the first event: 429 and 500–504.</summary>
    private protected virtual bool IsTransient(HttpStatusCode statusCode)
    {
        return ProtocolClientSupport.IsTransientStatusCode(statusCode);
    }

    /// <summary>
    ///     Whether the first SSE event of an attempt reports a transient failure, so the request is sent again like a
    ///     transient status; none by default. Asked only while a retry is left.
    /// </summary>
    private protected virtual bool IsTransientFirstEvent(SseEvent item)
    {
        return false;
    }

    /// <summary>What to do next after a non-success response, appended to its error; null for nothing.</summary>
    private protected virtual string? FailureHint(HttpStatusCode statusCode)
    {
        return null;
    }

    /// <summary>The event reader of one attempt.</summary>
    private protected abstract ProtocolStreamState CreateStreamState(string? secret);
}

/// <summary>
///     One attempt's request, and the credential that is cut out of server-provided error text (null cuts nothing).
/// </summary>
internal readonly record struct PreparedRequest(HttpRequestMessage Request, string? Secret);
