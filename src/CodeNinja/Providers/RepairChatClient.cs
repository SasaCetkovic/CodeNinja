using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CodeNinja.Providers;

public sealed record DiscardedCall(string CallId, string Name, string Arguments);

public sealed record DiscardedAttempt(
    string MessageId,
    int Attempt,
    string Reason,
    string? FinishReason,
    string Text,
    string Reasoning,
    IReadOnlyList<DiscardedCall> Calls) : IDiagnosticFields
{
    public JsonObject ToJsonObject()
    {
        return DiagnosticFields.From(this, ProvidersJsonContext.Diagnostics.DiscardedAttempt);
    }
}

/// <summary>FICC could execute a tool twice if it saw calls from an attempt that we later retry.</summary>
public sealed class RepairChatClient : DelegatingChatClient
{
    public const string DiscardKey = "cn.discard";
    public const string RetryReasonKey = "cn.retryReason";

    // Must match CodeNinja.Tools.InvalidToolCallTool.Name; Providers cannot reference Tools.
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

    private readonly ILogger<RepairChatClient> _logger;
    private readonly int _maxRepairs;
    private readonly Action<DiscardedAttempt>? _onDiscard;

    public RepairChatClient(IChatClient inner, int maxRepairs, ILogger<RepairChatClient> logger, Action<DiscardedAttempt>? onDiscard = null)
        : base(inner)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRepairs);
        _maxRepairs = maxRepairs;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _onDiscard = onDiscard;
    }

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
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

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Discarded attempts may have been folded into FICC's history; they never reach the model.
        var request = WithoutDiscarded(messages);
        var toolNames = new HashSet<string>(options?.Tools?.Select(t => t.Name) ?? [], StringComparer.Ordinal);

        for (var attempt = 1;; attempt++)
        {
            var state = new AttemptState(attempt);
            var stream = attempt > 1 && InnerClient is ProviderDiagnosticsChatClient diagnostics
                ? diagnostics.StreamAttemptAsync(request, options, repair: true, cancellationToken)
                : base.GetStreamingResponseAsync(request, options, cancellationToken);
            await foreach (var update in stream)
            {
                if (!state.Hold(update))
                {
                    yield return update;
                }
            }

            foreach (var update in Conclude(state, toolNames))
            {
                yield return update;
            }

            if (!state.Discarded)
            {
                yield break;
            }
        }
    }

    private List<ChatMessage> WithoutDiscarded(IEnumerable<ChatMessage> messages)
    {
        lock (_discarded)
        {
            return messages.Where(m => m.MessageId == null || !_discarded.Contains(m.MessageId)).ToList();
        }
    }

    private IEnumerable<ChatResponseUpdate> Conclude(AttemptState state, HashSet<string> toolNames)
    {
        var calls = state.Held.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).ToList();
        var reasoningText = state.Reasoning.ToString();
        var reason = Judge(calls, toolNames, state.ToolCallsFinish, reasoningText);

        if (reason == null)
        {
            foreach (var update in state.Held)
            {
                yield return update;
            }

            yield break;
        }

        if (state.Attempt <= _maxRepairs)
        {
            state.Discarded = true;

            yield return Discard(state, reason, calls, reasoningText);

            yield break;
        }

        // InvalidToolCall gives the model an `error:` result even if the attempt produced no usable call.
        if (calls.Count == 0)
        {
            yield return InvalidCallUpdate(state, reasoningText);

            yield break;
        }

        foreach (var update in state.Held)
        {
            update.Contents = update.Contents.Select(c => RewriteMalformed(c, toolNames)).ToList();

            yield return update;
        }
    }

    // Consumers may already have displayed text from this attempt and need its message ID to retract it.
    private ChatResponseUpdate Discard(AttemptState state, string reason, List<FunctionCallContent> calls, string reasoningText)
    {
        var rejectedId = state.MessageId ?? string.Empty;
        if (rejectedId.Length > 0)
        {
            lock (_discarded)
            {
                _discarded.Add(rejectedId);
            }
        }

        ReportDiscard(new DiscardedAttempt(
            rejectedId,
            state.Attempt,
            reason,
            state.FinishReason?.Value,
            state.Text.ToString(),
            reasoningText,
            calls.Select(c => new DiscardedCall(c.CallId, c.Name, RawArguments(c))).ToList()));

        return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            MessageId = state.MessageId,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [DiscardKey] = rejectedId,
                [RetryReasonKey] = reason
            }
        };
    }

    private static ChatResponseUpdate InvalidCallUpdate(AttemptState state, string reasoningText)
    {
        var raw = ExtractReasoningCall(reasoningText) ?? string.Empty;
        var synthesized = CreateInvalidCall($"call_{Guid.NewGuid():N}", string.Empty, raw);
        var update = new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            MessageId = state.MessageId,
            Contents = [synthesized]
        };

        if (state.Origin != null)
        {
            update.AdditionalProperties = new AdditionalPropertiesDictionary { ["cn.origin"] = state.Origin };
        }

        return update;
    }

    private static AIContent RewriteMalformed(AIContent content, HashSet<string> toolNames)
    {
        return content is FunctionCallContent call && IsMalformed(call, toolNames)
            ? CreateInvalidCall(call.CallId, call.Name, RawArguments(call))
            : content;
    }

    private static string? Judge(List<FunctionCallContent> calls, HashSet<string> toolNames, bool toolCallsFinish, string reasoning)
    {
        if (toolCallsFinish && calls.Count == 0)
        {
            return "tool_calls finish with no tool calls";
        }

        foreach (var call in calls)
        {
            if (CallProblem(call, toolNames) is { } problem)
            {
                return problem;
            }
        }

        if (calls.Count == 0 && ExtractReasoningCall(reasoning) != null)
        {
            return "tool call inside reasoning";
        }

        return null;
    }

    private static string? CallProblem(FunctionCallContent call, HashSet<string> toolNames)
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

        return null;
    }

    private static bool IsMalformed(FunctionCallContent call, HashSet<string> toolNames)
    {
        return string.IsNullOrWhiteSpace(call.Name) || !toolNames.Contains(call.Name) || call.Exception != null;
    }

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
            _logger.AttemptDiscarded(attempt);
            _onDiscard?.Invoke(attempt);
        }
        catch
        {
            // Diagnostics never break a turn.
        }
    }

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

    private sealed class AttemptState(int attempt)
    {
        private object? _origin;

        public int Attempt { get; } = attempt;

        public List<ChatResponseUpdate> Held { get; } = [];

        public StringBuilder Text { get; } = new();

        public StringBuilder Reasoning { get; } = new();

        public string? MessageId { get; private set; }

        public ChatFinishReason? FinishReason { get; private set; }

        public bool ToolCallsFinish { get; private set; }

        public object? Origin => _origin;

        public bool Discarded { get; set; }

        public bool Hold(ChatResponseUpdate update)
        {
            MessageId ??= update.MessageId;
            if (update.FinishReason != null)
            {
                FinishReason = update.FinishReason;
                ToolCallsFinish |= update.FinishReason == ChatFinishReason.ToolCalls;
            }

            if (_origin == null && update.AdditionalProperties != null)
            {
                update.AdditionalProperties.TryGetValue("cn.origin", out _origin);
            }

            var hasCalls = false;
            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case FunctionCallContent:
                        hasCalls = true;

                        break;
                    case TextReasoningContent reasoning:
                        Reasoning.Append(reasoning.Text);

                        break;
                    case TextContent text:
                        Text.Append(text.Text);

                        break;
                }
            }

            if (hasCalls)
            {
                Held.Add(update);
            }

            return hasCalls;
        }
    }
}
