using System.Diagnostics;
using System.Text;
using CodeNinja.Cli;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
/// Result status of executing a turn.
/// </summary>
public record TurnResult(bool IsSuccess, bool IsCancelled, Exception? Error = null, ChatMessage? AssistantMessage = null)
{
    public static TurnResult Success(ChatMessage message) => new(true, false, null, message);
    public static TurnResult Cancelled() => new(false, true, null, null);
    public static TurnResult Failed(Exception error) => new(false, false, error, null);
}

/// <summary>
/// Executes a prompt turn over the transcript and chat client (AD-2, AD-5).
/// Streams text and dimmed reasoning, collapses reasoning on answer start,
/// discards partial messages on failure, and commits completed exchange units.
/// </summary>
public class TurnLoop
{
    private readonly Session _session;
    private readonly IChatClient _chatClient;
    private readonly ITerminal _terminal;

    public TurnLoop(Session session, IChatClient chatClient, ITerminal terminal)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
    }

    public async Task<TurnResult> RunTurnAsync(
        string userPrompt,
        ChatMessage stablePrefix,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userPrompt);
        ArgumentNullException.ThrowIfNull(stablePrefix);

        // 1. Commit user message unit (AD-2)
        var userMessage = new ChatMessage(ChatRole.User, userPrompt);
        _session.CommitUserMessage(userMessage);

        // 2. Build request: stable prefix held outside transcript, followed by all transcript messages (AD-5)
        var requestMessages = new List<ChatMessage>(1 + _session.Transcript.Count)
        {
            stablePrefix
        };
        requestMessages.AddRange(_session.Transcript);

        // 3. Register turn cancellation for Ctrl+C interception (AC)
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var cancelRegistration = _terminal.RegisterTurnCancellation(linkedCts);

        var reasoningBuilder = new StringBuilder();
        var textBuilder = new StringBuilder();
        var reasoningStopwatch = new Stopwatch();
        bool hasReasoning = false;
        bool reasoningCollapsed = false;

        string? messageId = null;
        string? modelId = null;
        string? origin = null;
        string? protectedReasoning = null;

        try
        {
            var streamingResponse = _chatClient.GetStreamingResponseAsync(requestMessages, null, linkedCts.Token);

            await foreach (var update in streamingResponse.WithCancellation(linkedCts.Token).ConfigureAwait(false))
            {
                messageId ??= update.MessageId;
                modelId ??= update.ModelId;

                if (update.AdditionalProperties != null &&
                    update.AdditionalProperties.TryGetValue("cn.origin", out var originObj) &&
                    originObj is string originStr)
                {
                    origin ??= originStr;
                }

                bool hasUpdateContents = update.Contents != null && update.Contents.Count > 0;

                if (hasUpdateContents)
                {
                    foreach (var content in update.Contents!)
                    {
                        if (content is TextReasoningContent trc)
                        {
                            if (!hasReasoning)
                            {
                                hasReasoning = true;
                                reasoningStopwatch.Restart();
                            }

                            if (!string.IsNullOrEmpty(trc.Text))
                            {
                                reasoningBuilder.Append(trc.Text);
                                _terminal.WriteReasoningDelta(trc.Text);
                            }

                            if (trc.ProtectedData != null)
                            {
                                protectedReasoning ??= trc.ProtectedData.ToString();
                            }
                        }
                        else if (content is TextContent tc)
                        {
                            if (hasReasoning && !reasoningCollapsed)
                            {
                                reasoningCollapsed = true;
                                _terminal.CollapseReasoning(reasoningStopwatch.Elapsed);
                            }

                            if (!string.IsNullOrEmpty(tc.Text))
                            {
                                textBuilder.Append(tc.Text);
                                _terminal.Write(tc.Text);
                            }
                        }
                    }
                }
                else if (!string.IsNullOrEmpty(update.Text))
                {
                    if (hasReasoning && !reasoningCollapsed)
                    {
                        reasoningCollapsed = true;
                        _terminal.CollapseReasoning(reasoningStopwatch.Elapsed);
                    }

                    textBuilder.Append(update.Text);
                    _terminal.Write(update.Text);
                }
            }

            if (hasReasoning && !reasoningCollapsed)
            {
                reasoningCollapsed = true;
                _terminal.CollapseReasoning(reasoningStopwatch.Elapsed);
            }

            _terminal.WriteLine();

            // 4. Construct complete assistant message
            var assistantContents = new List<AIContent>();

            if (reasoningBuilder.Length > 0 || protectedReasoning != null)
            {
                var reasoningContent = new TextReasoningContent(reasoningBuilder.ToString())
                {
                    ProtectedData = protectedReasoning
                };
                assistantContents.Add(reasoningContent);
            }

            if (textBuilder.Length > 0)
            {
                assistantContents.Add(new TextContent(textBuilder.ToString()));
            }

            var assistantMessage = new ChatMessage(ChatRole.Assistant, assistantContents)
            {
                MessageId = messageId
            };

            if (!string.IsNullOrEmpty(origin))
            {
                assistantMessage.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                assistantMessage.AdditionalProperties["cn.origin"] = origin;
            }

            // 5. Commit assistant exchange unit to transcript (AD-2)
            _session.CommitAssistantExchange(assistantMessage);

            return TurnResult.Success(assistantMessage);
        }
        catch (OperationCanceledException)
        {
            // Turn cancelled: discard partial assistant message, keep completed units in transcript (AC)
            _terminal.WriteLine();
            _terminal.WriteError("Turn cancelled.");
            return TurnResult.Cancelled();
        }
        catch (Exception ex)
        {
            // Provider or turn error: discard partial assistant message, write to stderr, session remains usable (AC)
            _terminal.WriteLine();
            _terminal.WriteError($"Error: {ex.Message}");
            return TurnResult.Failed(ex);
        }
    }
}
