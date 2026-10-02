using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
/// One model request as seen by <see cref="ProviderDiagnosticsChatClient"/> (logged as a <c>provider</c> diagnostic
/// event): the model, <c>ok</c> or <c>error</c>, the finish reason, the token counts the provider reported (null when
/// it reported none) and, for a failure, the exception message (at most 500 characters).
/// </summary>
public sealed record ProviderCallRecord(
    string? Model,
    string Outcome,
    string? FinishReason,
    long? InputTokens,
    long? CachedInputTokens,
    long? OutputTokens,
    long? ReasoningTokens,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null);

/// <summary>
/// Innermost decorator over the protocol client: reports one <see cref="ProviderCallRecord"/> per streaming request
/// (so every repair attempt is its own record) and passes every update and exception through unchanged. A failure
/// after the caller's token is cancelled is not reported. Token counts come from MEAI <see cref="UsageContent"/>; this class never sees wire field names.
/// </summary>
public sealed class ProviderDiagnosticsChatClient : DelegatingChatClient
{
    public const string Ok = "ok";
    public const string Error = "error";
    private const int MaxErrorChars = 500;

    private readonly Action<ProviderCallRecord>? _onCall;

    public ProviderDiagnosticsChatClient(IChatClient inner, Action<ProviderCallRecord>? onCall)
        : base(inner)
    {
        _onCall = onCall;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            updates.Add(update);
        }

        return updates.ToChatResponse();
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string? model = options?.ModelId ?? InnerClient.GetService<ChatClientMetadata>()?.DefaultModelId;
        string? finishReason = null;
        UsageDetails? usage = null;

        // A failure after the caller cancelled is a cancellation, whatever exception the aborted request surfaced as;
        // an OperationCanceledException with a live token (e.g. an HttpClient timeout) is an error.
        IAsyncEnumerator<ChatResponseUpdate> enumerator;
        try
        {
            enumerator = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            ReportError(model, finishReason, usage, ex);
            throw;
        }

        try
        {
            while (true)
            {
                ChatResponseUpdate current;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    current = enumerator.Current;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    ReportError(model, finishReason, usage, ex);
                    throw;
                }

                if (current.FinishReason is { } reason)
                {
                    finishReason = reason.Value;
                }

                foreach (var content in current.Contents)
                {
                    if (content is UsageContent uc)
                    {
                        usage = uc.Details;
                    }
                }

                yield return current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }

        Report(new ProviderCallRecord(
            model,
            Ok,
            finishReason,
            usage?.InputTokenCount,
            usage?.CachedInputTokenCount,
            usage?.OutputTokenCount,
            usage?.ReasoningTokenCount));
    }

    private void ReportError(string? model, string? finishReason, UsageDetails? usage, Exception ex)
    {
        string message = ex.Message;
        if (message.Length > MaxErrorChars)
        {
            message = message[..MaxErrorChars];
        }

        Report(new ProviderCallRecord(
            model,
            Error,
            finishReason,
            usage?.InputTokenCount,
            usage?.CachedInputTokenCount,
            usage?.OutputTokenCount,
            usage?.ReasoningTokenCount,
            message));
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
    }
}
