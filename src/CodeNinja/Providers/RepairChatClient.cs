using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using CodeNinja.Config;
using CodeNinja.Utilities;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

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
    IReadOnlyList<DiscardedCall> Calls) : IDiagnosticFields
{
    public JsonObject ToJsonObject()
    {
        return DiagnosticFields.From(this, ProvidersJsonContext.Diagnostics.TypeInfo<DiscardedAttempt>());
    }
}

/// <summary>
///     Repair decorator between FICC and the protocol client: streams text and reasoning live, holds an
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
    ///     duplicated as a literal because Providers may not reference Tools, and pinned by a test.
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

    private readonly ILogger<RepairChatClient> _logger;
    private readonly int _maxRepairs;
    private readonly Action<DiscardedAttempt>? _onDiscard;

    /// <param name="logger">Where each discarded attempt's <c>retry</c> event goes.</param>
    /// <param name="onDiscard">Also gets each discarded attempt, for uses other than the log.</param>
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
            await foreach (var update in base.GetStreamingResponseAsync(request, options, cancellationToken))
            {
                // Text and reasoning stream live; an update with a tool call is held until the attempt is judged.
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

    /// <summary>
    ///     The updates that end an attempt: its held updates when it is well formed; a <c>cn.discard</c> marker when it is
    ///     malformed and repairs remain, after which the attempt is <see cref="AttemptState.Discarded" />; otherwise its
    ///     malformed calls rewritten to <c>InvalidToolCall</c>.
    /// </summary>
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

        // Repairs exhausted: rewrite malformed calls to InvalidToolCall so the choke point answers with `error:`.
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

    /// <summary>Records the attempt as discarded, reports it, and returns the <c>cn.discard</c> marker that announces it.</summary>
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

    /// <summary>
    ///     The one update of an attempt that made no call: a synthesized <c>InvalidToolCall</c> carrying the reasoning from
    ///     its first tool-call marker, stamped with the attempt's origin.
    /// </summary>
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

    /// <summary>Why <paramref name="call" /> is malformed, or null when it is well formed.</summary>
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
            _logger.AttemptDiscarded(attempt);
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

    /// <summary>
    ///     What one attempt's stream has shown: the held tool-call updates, the streamed text and reasoning, the first
    ///     message id, the last finish reason, whether any finish reason was <c>tool_calls</c>, and the first origin stamp.
    /// </summary>
    private sealed class AttemptState(int attempt)
    {
        private object? _origin;

        /// <summary>The attempt's number, from 1.</summary>
        public int Attempt { get; } = attempt;

        public List<ChatResponseUpdate> Held { get; } = [];

        public StringBuilder Text { get; } = new();

        public StringBuilder Reasoning { get; } = new();

        public string? MessageId { get; private set; }

        public ChatFinishReason? FinishReason { get; private set; }

        public bool ToolCallsFinish { get; private set; }

        public object? Origin => _origin;

        /// <summary>Whether the attempt was rejected and is requested again.</summary>
        public bool Discarded { get; set; }

        /// <summary>Records <paramref name="update" />; returns whether it carries a tool call, which holds it back.</summary>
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
