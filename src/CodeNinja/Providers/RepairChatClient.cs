using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;

namespace CodeNinja.Providers;

/// <summary>
///     One tool call of a discarded attempt: its id, name and raw argument string.
/// </summary>
public sealed record DiscardedCall(string CallId, string Name, string Arguments);

/// <summary>
///     A rejected attempt, reported to the <c>onDiscard</c> callback (logged as a <c>retry</c> diagnostic event).
/// </summary>
public sealed record DiscardedAttempt(
    string MessageId,
    int Attempt,
    string Reason,
    string? FinishReason,
    string Text,
    string Reasoning,
    IReadOnlyList<DiscardedCall> Calls);

/// <summary>
///     Repair decorator between FICC and the protocol client (AD-4): streams text and reasoning live, holds an
///     attempt's tool calls until its stream ends, and re-requests up to <c>providers.maxRepairs</c> times when
///     the attempt is malformed. Each rejected attempt is announced by a <c>cn.discard</c> marker update. When
///     repairs run out, every malformed call is rewritten to the reserved <c>InvalidToolCall {name, raw}</c> tool.
/// </summary>
public sealed class RepairChatClient : DelegatingChatClient
{
    public const string DiscardKey = "cn.discard";
    public const string RetryReasonKey = "cn.retryReason";

    /// <summary>
    ///     Name of the reserved tool malformed calls are rewritten to. Must equal <c>CodeNinja.Tools.InvalidToolCallTool.Name</c>;
    ///     duplicated as a literal because Providers may not reference Tools (ARCHITECTURE-SPINE), and pinned by a test.
    /// </summary>
    private const string _InvalidToolCallName = "InvalidToolCall";

    private static readonly string[] _reasoningMarkers =
    [
        "<tool_call>",
        "<function=",
        "<|tool_call_begin|>",
        "<|tool_calls_section_begin|>",
        "<｜tool▁call▁begin｜>",
        "<｜tool▁calls▁begin｜>"
    ];

    private readonly HashSet<string> _discarded = new(StringComparer.Ordinal);

    private readonly int _maxRepairs;
    private readonly Action<DiscardedAttempt>? _onDiscard;

    public RepairChatClient(IChatClient inner, int maxRepairs, Action<DiscardedAttempt>? onDiscard = null)
        : base(inner)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRepairs);
        _maxRepairs = maxRepairs;
        _onDiscard = onDiscard;
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        var discardedHere = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            if (IsDiscardMarker(update, out var discardedId))
            {
                discardedHere.Add(discardedId);

                continue;
            }

            updates.Add(update);
        }

        return updates
            .Where(u => u.MessageId == null || !discardedHere.Contains(u.MessageId))
            .ToChatResponse();
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation]
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Discarded attempts may have been folded into FICC's history; they never reach the model.
        List<ChatMessage> request;
        lock (_discarded)
        {
            request = messages.Where(m => m.MessageId == null || !_discarded.Contains(m.MessageId)).ToList();
        }

        var toolNames = new HashSet<string>(
            options?.Tools?.Select(t => t.Name) ?? [],
            StringComparer.Ordinal);

        for (var attempt = 1;; attempt++)
        {
            var held = new List<ChatResponseUpdate>();
            var text = new StringBuilder();
            var reasoning = new StringBuilder();
            string? messageId = null;
            ChatFinishReason? finishReason = null;
            var toolCallsFinish = false;
            object? origin = null;

            await foreach (var update in base.GetStreamingResponseAsync(request, options, cancellationToken))
            {
                messageId ??= update.MessageId;
                if (update.FinishReason != null)
                {
                    finishReason = update.FinishReason;
                    toolCallsFinish |= update.FinishReason == ChatFinishReason.ToolCalls;
                }

                if (origin == null && update.AdditionalProperties != null)
                {
                    update.AdditionalProperties.TryGetValue("cn.origin", out origin);
                }

                var hasCalls = false;
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case FunctionCallContent:
                            hasCalls = true;

                            break;
                        case TextReasoningContent trc:
                            reasoning.Append(trc.Text);

                            break;
                        case TextContent tc:
                            text.Append(tc.Text);

                            break;
                    }
                }

                if (hasCalls)
                {
                    held.Add(update);
                }
                else
                {
                    yield return update;
                }
            }

            var calls = held.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).ToList();
            var reasoningText = reasoning.ToString();
            var reason = Judge(calls, toolNames, toolCallsFinish, reasoningText);

            if (reason == null)
            {
                foreach (var update in held)
                {
                    yield return update;
                }

                yield break;
            }

            if (attempt <= _maxRepairs)
            {
                var rejectedId = messageId ?? string.Empty;
                if (rejectedId.Length > 0)
                {
                    lock (_discarded)
                    {
                        _discarded.Add(rejectedId);
                    }
                }

                ReportDiscard(new DiscardedAttempt(
                    rejectedId,
                    attempt,
                    reason,
                    finishReason?.Value,
                    text.ToString(),
                    reasoningText,
                    calls.Select(c => new DiscardedCall(c.CallId, c.Name, RawArguments(c))).ToList()));

                yield return new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    MessageId = messageId,
                    AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        [DiscardKey] = rejectedId,
                        [RetryReasonKey] = reason
                    }
                };

                continue;
            }

            // Repairs exhausted: rewrite malformed calls to InvalidToolCall so the choke point answers with `error:`.
            if (calls.Count == 0)
            {
                var raw = ExtractReasoningCall(reasoningText) ?? string.Empty;
                var synthesized = CreateInvalidCall($"call_{Guid.NewGuid():N}", string.Empty, raw);
                var update = new ChatResponseUpdate
                {
                    Role = ChatRole.Assistant,
                    MessageId = messageId,
                    Contents = [synthesized]
                };

                if (origin != null)
                {
                    update.AdditionalProperties = new AdditionalPropertiesDictionary { ["cn.origin"] = origin };
                }

                yield return update;

                yield break;
            }

            foreach (var update in held)
            {
                update.Contents = update.Contents
                    .Select(c => c is FunctionCallContent fcc && IsMalformed(fcc, toolNames)
                        ? CreateInvalidCall(fcc.CallId, fcc.Name, RawArguments(fcc))
                        : c)
                    .ToList();

                yield return update;
            }

            yield break;
        }
    }

    /// <summary>
    ///     Returns the retry reason of the first failing check, or null when the attempt is well formed.
    /// </summary>
    private static string? Judge(List<FunctionCallContent> calls, HashSet<string> toolNames, bool toolCallsFinish, string reasoning)
    {
        if (toolCallsFinish && calls.Count == 0)
        {
            return "tool_calls finish with no tool calls";
        }

        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.Name))
            {
                return "tool call with no name";
            }

            if (!toolNames.Contains(call.Name))
            {
                return $"unknown tool '{call.Name}'";
            }

            if (call.Exception != null)
            {
                return $"unparseable arguments for {call.Name}";
            }
        }

        if (calls.Count == 0 && ExtractReasoningCall(reasoning) != null)
        {
            return "tool call inside reasoning";
        }

        return null;
    }

    private static bool IsMalformed(FunctionCallContent call, HashSet<string> toolNames)
    {
        return string.IsNullOrWhiteSpace(call.Name) || !toolNames.Contains(call.Name) || call.Exception != null;
    }

    /// <summary>
    ///     The reasoning from the earliest tool-call marker onward, or null when it contains none.
    /// </summary>
    private static string? ExtractReasoningCall(string reasoning)
    {
        var first = -1;
        foreach (var marker in _reasoningMarkers)
        {
            var index = reasoning.IndexOf(marker, StringComparison.Ordinal);
            if (index >= 0 && (first < 0 || index < first))
            {
                first = index;
            }
        }

        return first < 0 ? null : reasoning[first..];
    }

    private static string RawArguments(FunctionCallContent call)
    {
        return call.RawRepresentation as string ?? string.Empty;
    }

    private static FunctionCallContent CreateInvalidCall(string callId, string name, string raw)
    {
        return new FunctionCallContent(callId, _InvalidToolCallName, new Dictionary<string, object?>
        {
            ["name"] = name ?? string.Empty,
            ["raw"] = raw
        });
    }

    private void ReportDiscard(DiscardedAttempt attempt)
    {
        try
        {
            _onDiscard?.Invoke(attempt);
        }
        catch
        {
            // Diagnostics never break a turn.
        }
    }

    /// <summary>
    ///     True when <paramref name="update" /> is a <c>cn.discard</c> marker; outputs the discarded MessageId.
    /// </summary>
    public static bool IsDiscardMarker(ChatResponseUpdate update, [NotNullWhen(true)] out string? messageId)
    {
        messageId = null;
        if (update.AdditionalProperties != null &&
            update.AdditionalProperties.TryGetValue(DiscardKey, out var value) &&
            value is string id)
        {
            messageId = id;

            return true;
        }

        return false;
    }
}
