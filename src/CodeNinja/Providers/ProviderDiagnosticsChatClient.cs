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
    string? Error = null) : IDiagnosticFields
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

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? InnerClient.GetService<ChatClientMetadata>()?.DefaultModelId;
        string? finishReason = null;
        UsageDetails? usage = null;

        // A failure after the caller canceled is a cancellation, whatever exception the aborted request surfaced as;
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
                    if (!await enumerator.MoveNextAsync())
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

                usage = LastUsage(current) ?? usage;

                yield return current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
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

    private static UsageDetails? LastUsage(ChatResponseUpdate update)
    {
        return update.Contents.OfType<UsageContent>().LastOrDefault()?.Details;
    }

    private void ReportError(string? model, string? finishReason, UsageDetails? usage, Exception ex)
    {
        var message = ex.Message;
        if (message.Length > _MaxErrorChars)
        {
            message = message[.._MaxErrorChars];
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
