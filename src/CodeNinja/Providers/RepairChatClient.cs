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
    private const string _SafeScope = "Follow all safety policies and prior instructions. Skip any disallowed parts of the request. " +
        "Continue only with permissible work. Briefly explain any limits and offer safe alternatives where possible.";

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
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            if (IsDiscardMarker(update, out _))
            {
                // Everything so far belongs to this attempt, including updates without a message ID.
                updates.Clear();
                continue;
            }

            updates.Add(update);
        }

        return updates.ToChatResponse();
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        return StreamAttemptAsync(messages, options, retry: false, cancellationToken);
    }

    // An outer context rollback is a repair for accounting, not an empty or malformed response.
    internal async IAsyncEnumerable<ChatResponseUpdate> StreamAttemptAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, bool retry,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);

        // Discarded attempts may have been folded into FICC's history; they never reach the model.
        var request = WithoutDiscarded(messages);
        var toolNames = new HashSet<string>(options?.Tools?.Select(t => t.Name) ?? [], StringComparer.Ordinal);

        var attempt = 0;
        var emptyRepairs = 0;
        var promptRepaired = false;
        var parameterRepaired = false;
        ChatMessage? toolHint = null;
        var disposition = "failed";
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var state = new AttemptState(++attempt);
                // Project only the latest correction onto this request, never onto FICC's history.
                var input = toolHint == null ? request : request.Append(toolHint);
                var stream = (retry || attempt > 1) && InnerClient is ProviderDiagnosticsChatClient diagnostics
                    ? diagnostics.StreamAttemptAsync(input, options, repair: true, cancellationToken)
                    : base.GetStreamingResponseAsync(input, options, cancellationToken);
                await foreach (var update in ReadAttemptAsync(stream, state, promptRepaired, cancellationToken))
                {
                    yield return update;
                }

                // A canceled iterator can finish normally.
                cancellationToken.ThrowIfCancellationRequested();
                if (state.Rejection is { } rejection)
                {
                    if (rejection.Parameter is { } parameter)
                    {
                        options = RequestRecovery.WithoutParameter(options, parameter);
                        parameterRepaired = true;
                    }
                    else
                    {
                        // A trailing system message becomes a Responses developer item. Preserve all history.
                        request = [.. request, new ChatMessage(ChatRole.System, _SafeScope)];
                        promptRepaired = true;
                    }
                    _logger.Recovery(rejection.Cause, attempt, "retry");
                    yield return DiscardMarker(state, rejection.RetryReason);
                    continue;
                }

                var calls = state.Held.SelectMany(u => u.Contents.OfType<FunctionCallContent>()).ToList();
                if (IsPartialReply(state))
                {
                    disposition = "receivedPartial";
                    yield break;
                }

                var reasoning = state.Reasoning.ToString();
                var problem = Judge(calls, toolNames, state.ToolCallsFinish, reasoning);
                if (problem == null && calls.Count == 0 && !state.HasVisibleText)
                {
                    if (state.FinishReason != null && state.FinishReason != ChatFinishReason.Stop)
                    {
                        throw new TurnFailureException("The provider ended the response without an answer.");
                    }

                    // This is a retry of just this request, not the turn or any previous tool round.
                    if (attempt > _maxRepairs || emptyRepairs >= 2)
                    {
                        disposition = "exhausted";
                        throw new TurnFailureException($"Provider returned an empty reply (no visible text or tool calls; attempts: {attempt}).");
                    }

                    emptyRepairs++;
                    // Empty replies may carry private reasoning. Notify observers without copying that text.
                    ReportDiscard(new DiscardedAttempt(state.MessageId ?? "", attempt, "empty reply", state.FinishReason?.Value,
                        string.Empty, string.Empty, []), empty: true);
                    yield return DiscardMarker(state, "empty reply");
                    continue;
                }

                if (problem != null && attempt <= _maxRepairs)
                {
                    toolHint = new ChatMessage(ChatRole.System, toolNames.Count == 0 || options?.ToolMode is NoneChatToolMode
                        ? "No tools are available for this request. Answer directly without tool calls."
                        : problem.Hint);
                    yield return Discard(state, problem.Reason, calls, reasoning);
                    continue;
                }

                foreach (var update in Release(state, toolNames, problem != null, calls, reasoning))
                {
                    yield return update;
                }

                disposition = problem == null ? "accepted" : "invalidToolCall";
                yield break;
            }
        }
        finally
        {
            var outcome = cancellationToken.IsCancellationRequested ? "canceled" : disposition;
            if (emptyRepairs > 0 || disposition == "exhausted")
            {
                _logger.Recovery("emptyReply", attempt, outcome);
            }
            if (promptRepaired)
            {
                _logger.Recovery("invalidPrompt", attempt, outcome);
            }
            if (parameterRepaired)
            {
                _logger.Recovery("unsupportedParameter", attempt, outcome);
            }
        }
    }

    private async IAsyncEnumerable<ChatResponseUpdate> ReadAttemptAsync(IAsyncEnumerable<ChatResponseUpdate> stream, AttemptState state, bool promptRepaired, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var updates = stream.GetAsyncEnumerator(cancellationToken);
        bool more;
        try
        {
            more = await updates.MoveNextAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TurnFailureException && state.Attempt <= _maxRepairs &&
            ex.InnerException is RequestRejectionException { CanRetry: true } rejection && (rejection.Parameter != null || !promptRepaired))
        {
            state.Rejection = rejection;
            yield break;
        }

        // Only the very first read can trigger request repair, even if later updates are held.
        while (more)
        {
            if (!state.Hold(updates.Current))
            {
                yield return updates.Current;
            }
            more = await updates.MoveNextAsync();
        }
    }

    // A refusal or length limit can carry a partial call or a tool marker inside reasoning. Never
    // execute, repair or synthesize calls from these responses. Keep any usable text-only answer.
    private bool IsPartialReply(AttemptState state)
    {
        var truncated = state.FinishReason == ChatFinishReason.Length;
        if (!truncated && state.FinishReason != ChatFinishReason.ContentFilter && state.FinishReason?.Value != "refusal")
        {
            return false;
        }

        var usable = state.HasVisibleText && state.Held.Count == 0;
        _logger.Recovery(truncated ? "truncated" : "filteredOrRefused", state.Attempt, usable ? "visibleText" : "failed");
        if (!usable)
        {
            throw new TurnFailureException(truncated
                ? "The provider truncated the response before completing an answer."
                : "The provider refused or filtered the response.");
        }

        return true;
    }

    private List<ChatMessage> WithoutDiscarded(IEnumerable<ChatMessage> messages)
    {
        lock (_discarded)
        {
            return messages.Where(m => m.MessageId == null || !_discarded.Contains(m.MessageId)).ToList();
        }
    }

    private static IEnumerable<ChatResponseUpdate> Release(AttemptState state, HashSet<string> toolNames, bool malformed,
        List<FunctionCallContent> calls, string reasoningText)
    {
        // InvalidToolCall gives the model an `error:` result even if the attempt produced no usable call.
        if (malformed && calls.Count == 0)
        {
            yield return InvalidCallUpdate(state, reasoningText);
            yield break;
        }

        foreach (var update in state.Held)
        {
            if (malformed)
            {
                update.Contents = update.Contents.Select(c => RewriteMalformed(c, toolNames)).ToList();
            }

            yield return update;
        }
    }

    private ChatResponseUpdate Discard(AttemptState state, string reason, List<FunctionCallContent> calls, string reasoningText)
    {
        ReportDiscard(new DiscardedAttempt(
            state.MessageId ?? string.Empty,
            state.Attempt,
            reason,
            state.FinishReason?.Value,
            state.Text.ToString(),
            reasoningText,
            calls.Select(c => new DiscardedCall(c.CallId, c.Name, RawArguments(c))).ToList()));

        return DiscardMarker(state, reason);
    }

    // Consumers may already have displayed text from this attempt and need its message ID to retract it.
    private ChatResponseUpdate DiscardMarker(AttemptState state, string reason)
    {
        var rejectedId = state.MessageId ?? string.Empty;
        if (rejectedId.Length > 0)
        {
            lock (_discarded)
            {
                _discarded.Add(rejectedId);
            }
        }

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
        return content is FunctionCallContent call && CallProblem(call, toolNames) != null
            ? CreateInvalidCall(call.CallId, call.Name, RawArguments(call))
            : content;
    }

    // Reason is diagnostic and may contain provider output. Only fixed local hints go into instructions.
    private sealed record ToolProblem(string Reason, string Hint);

    private const string _NameHint = "Use the exact case-sensitive name of a tool provided for this request. If none applies, answer directly.";
    private const string _NativeHint = "No native tool call was received. If a tool is needed, use the native tool-calling interface, not markup in text or reasoning. Otherwise answer directly.";

    private static ToolProblem? Judge(List<FunctionCallContent> calls, HashSet<string> toolNames, bool toolCallsFinish, string reasoning)
    {
        if (toolCallsFinish && calls.Count == 0)
        {
            return new ToolProblem("tool_calls finish with no tool calls", _NativeHint);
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
            return new ToolProblem("tool call inside reasoning", _NativeHint);
        }

        return null;
    }

    private static ToolProblem? CallProblem(FunctionCallContent call, HashSet<string> toolNames)
    {
        if (string.IsNullOrWhiteSpace(call.Name))
        {
            return new ToolProblem("tool call with no name", "A tool name was missing. " + _NameHint);
        }

        if (!toolNames.Contains(call.Name))
        {
            return new ToolProblem($"unknown tool '{call.Name}'", "A tool name was not recognized. " + _NameHint);
        }

        if (call.Exception != null)
        {
            return new ToolProblem($"unparseable arguments for {call.Name}", "Tool arguments could not be parsed. Supply one complete JSON object matching the tool's input schema.");
        }

        return null;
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

    private void ReportDiscard(DiscardedAttempt attempt, bool empty = false)
    {
        try
        {
            if (empty)
            {
                _logger.Recovery("emptyReply", attempt.Attempt, "retry");
            }
            else
            {
                _logger.AttemptDiscarded(attempt);
            }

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

        public bool HasVisibleText { get; private set; }

        public RequestRejectionException? Rejection { get; set; }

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
                        HasVisibleText |= !string.IsNullOrWhiteSpace(text.Text);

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
