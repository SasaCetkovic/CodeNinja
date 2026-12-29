using System.Net;
using System.Runtime.CompilerServices;
using CodeNinja.Providers;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>Inside function invocation: a rollback can retry this request, never a tool round.</summary>
internal sealed class ArchiveChatClient(IChatClient inner, ContextArchive archive, Action<string> warn, bool readOnly = false) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // Non-streaming requests are read-only goal checks and question forks, not execution loops.
        return base.GetResponseAsync(archive.Project(messages), options, cancellationToken);
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (readOnly || archive.TakeProposal() is not { } proposal)
        {
            await foreach (var update in base.GetStreamingResponseAsync(archive.Project(messages), options, cancellationToken))
            {
                yield return update;
            }
            yield break;
        }

        // Freeze FICC's input, not a reconstruction from the session: retain live provider metadata,
        // discarded-attempt filtering, parallel call ordering and any meter blocks exactly as issued.
        var original = messages.ToArray();
        var retry = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var updates = SendAsync(archive.Project(original, retry ? null : proposal), options, retry, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            var received = false;
            while (true)
            {
                bool more;
                try
                {
                    more = await updates.MoveNextAsync();
                }
                catch (Exception ex) when (!received && Rejected(ex) && !cancellationToken.IsCancellationRequested)
                {
                    if (retry)
                    {
                        throw new TurnFailureException("Provider rejected both context views. Use /context reset, disable context.archive or try /handoff.");
                    }
                    warn("Provider rejected the context change; retrying once with the last accepted view.");
                    retry = true;
                    break;
                }

                if (!more)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (received && !retry)
                    {
                        archive.Accept(proposal);
                    }
                    yield break;
                }

                // Forward leading repair notifications immediately. Even an empty provider update closes rollback for good.
                var update = updates.Current;
                received = received || !RepairChatClient.IsDiscardMarker(update, out _) || update.Contents.Count != 0;
                yield return update;
            }
        }
    }

    // Keep synchronous provider failures inside the same first MoveNextAsync as asynchronous failures.
    private async IAsyncEnumerable<ChatResponseUpdate> SendAsync(IEnumerable<ChatMessage> request, ChatOptions? options, bool retry,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var stream = retry && InnerClient is RepairChatClient repair
            ? repair.StreamAttemptAsync(request, options, retry: true, cancellationToken)
            : base.GetStreamingResponseAsync(request, options, cancellationToken);
        await foreach (var update in stream)
        {
            yield return update;
        }
    }

    private static bool Rejected(Exception error)
    {
        if (ContextOverflow.IsContextTooLong(error) ||
            error is not HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity } &&
            !(error is TurnFailureException && error.Message.Contains("invalid_request_error", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // Do not turn generic parameter, model or account errors into another billable request.
        var reason = error.Message;
        return reason.Contains("tool_result", StringComparison.OrdinalIgnoreCase) || reason.Contains("tool result", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("function_call_output", StringComparison.OrdinalIgnoreCase) || reason.Contains("tool_call_id", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("messages[", StringComparison.OrdinalIgnoreCase) || reason.Contains("input[", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("projection", StringComparison.OrdinalIgnoreCase) || reason.Contains("[archived ", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("archived result", StringComparison.OrdinalIgnoreCase);
    }
}
