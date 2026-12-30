using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

public abstract class ProtocolChatClient : IChatClient
{
    private readonly bool _disposeHttpClient;
    private readonly TimeSpan _initialBackoff;
    private readonly int _maxRetries;
    private readonly string _originProvider;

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

    private string Origin => ProtocolClientSupport.Origin(_originProvider, ModelId, Protocol);

    private protected HttpClient HttpClient { get; }

    private protected Profile Profile { get; }

    // Change effort without replacing the transport or losing the prompt-cache identity.
    internal string? SelectedEffort
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value);
    }

    // Extras replace the whole top-level field, even when effort is nested inside it.
    private protected abstract string EffortField { get; }

    internal (string Key, string? Level)? EffortOverride
    {
        get
        {
            var extra = ProtocolClientSupport.BodyExtras(Profile).FirstOrDefault(extra => extra.Key == EffortField);
            if (extra.Key is null)
            {
                return null;
            }

            var value = extra.Value;
            if (this is not ChatCompletionsClient)
            {
                value = value.ValueKind == JsonValueKind.Object && value.TryGetProperty("effort", out var nested) ? nested : default;
            }

            return (extra.Key, value.ValueKind == JsonValueKind.String ? value.GetString() : null);
        }
    }

    private protected string OriginProvider => _originProvider;

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        return StreamAsync(chatMessages, options, null, cancellationToken);
    }

    // Diagnostics also needs the final usage on failure, when no trailing UsageContent is emitted.
    internal async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(IEnumerable<ChatMessage> chatMessages, ChatOptions? options,
        Action<ProtocolStreamState>? observe, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chatMessages);

        var effectiveModelId = options?.ModelId ?? ModelId;
        var origin = ProtocolClientSupport.Origin(_originProvider, effectiveModelId, Protocol);

        // Built once: every attempt sends the same bytes.
        var body = BuildRequestBody(chatMessages, options, effectiveModelId, origin);

        // If a profile replaces input, a temporary Responses developer item would never reach the provider.
        var allowPromptRepair = this is ResponsesClient && !ProtocolClientSupport.BodyExtras(Profile).Any(extra => extra.Key == "input");
        var recovery = new RequestRecovery(body, allowPromptRepair, this is ChatCompletionsClient);
        var request = new SseRequest(
            HttpClient,
            ct => PrepareRequestAsync(body, ct),
            IsTransient,
            FailureHint,
            _maxRetries,
            _initialBackoff,
            IsTransientFirstEvent: IsTransientFirstEvent,
            Recovery: recovery);
        await using var attempt = await ProtocolClientSupport.OpenAsync(request, cancellationToken);
        var state = CreateStreamState(attempt.Secret);
        state.Recovery = recovery;
        observe?.Invoke(state);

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

    private static StreamStep ReadStep(SseAttempt attempt, ProtocolStreamState state)
    {
        using var item = attempt.Events.Current.Data;

        return state.Handle(item);
    }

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

    private IEnumerable<List<AIContent>> TrailingContents(ProtocolStreamState state)
    {
        // The loop keeps one protected string per assistant message, so all of it goes in one update.
        if (state.ProtectedReasoning is { } protectedReasoning)
        {
            yield return [new TextReasoningContent(string.Empty) { ProtectedData = protectedReasoning }];
        }

        if (state.Calls.HasCalls)
        {
            var calls = state.Calls.GetFunctionCalls(SessionCallIds);
            if (calls.Count > 0)
            {
                yield return calls.Cast<AIContent>().ToList();
            }
        }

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

    private protected abstract byte[] BuildRequestBody(IEnumerable<ChatMessage> chatMessages, ChatOptions? options, string effectiveModelId, string origin);

    private protected abstract ValueTask<PreparedRequest> PrepareRequestAsync(byte[] body, CancellationToken cancellationToken);

    private protected virtual bool IsTransient(HttpStatusCode statusCode)
    {
        return ProtocolClientSupport.IsTransientStatusCode(statusCode);
    }

    private protected virtual bool IsTransientFirstEvent(SseEvent item)
    {
        return RequestRecovery.IsTransientFirstEvent(item);
    }

    private protected virtual string? FailureHint(HttpStatusCode statusCode)
    {
        return null;
    }

    private protected abstract ProtocolStreamState CreateStreamState(string? secret);
}

internal readonly record struct PreparedRequest(HttpRequestMessage Request, string? Secret);
