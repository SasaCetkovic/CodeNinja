using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Providers;

// An unreported token count is unknown, not zero.
public sealed record ProviderCallRecord(
    string? Model,
    string Outcome,
    string? FinishReason,
    long? InputTokens,
    long? CachedInputTokens,
    long? OutputTokens,
    long? ReasoningTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? CacheWriteTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    decimal? ReportedCostUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Repair = false) : IDiagnosticFields
{
    public JsonObject ToJsonObject()
    {
        return DiagnosticFields.From(this, ProvidersJsonContext.Diagnostics.ProviderCallRecord);
    }
}

/// <summary>Wrap the protocol client inside <see cref="RepairChatClient" /> so each repair attempt gets its own record.</summary>
public sealed class ProviderDiagnosticsChatClient : DelegatingChatClient
{
    public const string Ok = "ok";
    public const string Error = "error";
    private const int _MaxErrorChars = 500;

    private readonly ILogger<ProviderDiagnosticsChatClient> _logger;
    private readonly Action<ProviderCallRecord>? _onCall;

    public ProviderDiagnosticsChatClient(IChatClient inner, ILogger<ProviderDiagnosticsChatClient> logger, Action<ProviderCallRecord>? onCall = null)
        : base(inner)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _onCall = onCall;
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            updates.Add(update);
        }

        return updates.ToChatResponse();
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        return StreamAttemptAsync(messages, options, repair: false, cancellationToken);
    }

    internal async IAsyncEnumerable<ChatResponseUpdate> StreamAttemptAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, bool repair,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var model = options?.ModelId ?? InnerClient.GetService<ChatClientMetadata>()?.DefaultModelId;
        string? finishReason = null;
        UsageDetails? usage = null;
        ProtocolStreamState? state = null;

        void Complete(Exception? failure = null)
        {
            var message = ContextOverflow.FailureMessage(failure);
            if (message?.Length > _MaxErrorChars)
            {
                message = message[.._MaxErrorChars];
            }

            usage ??= state?.Usage;
            Report(new ProviderCallRecord(
                model,
                failure == null ? Ok : Error,
                finishReason,
                usage?.InputTokenCount,
                usage?.CachedInputTokenCount,
                usage?.OutputTokenCount,
                usage?.ReasoningTokenCount,
                message,
                state?.CacheWriteTokens,
                state?.ReportedCostUsd,
                repair));
        }

        // A failure after the caller canceled is a cancellation, whatever exception the aborted request surfaced as;
        // an OperationCanceledException with a live token (e.g. an HttpClient timeout) is an error.
        IAsyncEnumerator<ChatResponseUpdate> enumerator;
        try
        {
            var stream = InnerClient is ProtocolChatClient protocol
                ? protocol.StreamAsync(messages, options, current => state = current, cancellationToken)
                : base.GetStreamingResponseAsync(messages, options, cancellationToken);
            enumerator = stream.GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Complete(ex);
            throw;
        }

        try
        {
            while (true)
            {
                ChatResponseUpdate current;
                try
                {
                    if (!await enumerator.MoveNextAsync())
                    {
                        break;
                    }

                    current = enumerator.Current;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    Complete(ex);
                    throw;
                }

                if (current.FinishReason is { } reason)
                {
                    finishReason = reason.Value;
                }

                usage = current.Contents.OfType<UsageContent>().LastOrDefault()?.Details ?? usage;
                yield return current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        // Some providers stop yielding on cancellation rather than throwing.
        if (!cancellationToken.IsCancellationRequested)
        {
            Complete();
        }
    }

    private void Report(ProviderCallRecord record)
    {
        try
        {
            _onCall?.Invoke(record);
        }
        catch
        {
            // Diagnostics never break a turn.
        }

        try
        {
            _logger.ProviderCall(record);
        }
        catch
        {
            // Diagnostics never break a turn.
        }
    }
}
