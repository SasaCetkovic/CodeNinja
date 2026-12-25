using System.Diagnostics;
using System.Text;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

/// <summary>
///     Result status of executing a turn.
/// </summary>
public record TurnResult(bool IsSuccess, bool IsCanceled, Exception? Error = null, ChatMessage? AssistantMessage = null)
{
    /// <summary>Whether the turn stopped for a handoff (<see cref="HandedOff" />).</summary>
    public bool IsHandedOff { get; init; }

    /// <summary>
    ///     Full path of the last plan the turn wrote in plan mode; set only on a successful turn.
    /// </summary>
    public string? PlanPath { get; init; }

    /// <summary>
    ///     The tool calls of the turn's rounds that were committed with every call answered (a goal's stall check reads
    ///     it); calls committed as not executed are not counted. Set on a successful or handed-off turn.
    /// </summary>
    public int ToolCalls { get; init; }

    public static TurnResult Success(ChatMessage message)
    {
        return new TurnResult(IsSuccess: true, IsCanceled: false, AssistantMessage: message);
    }

    public static TurnResult Canceled()
    {
        return new TurnResult(IsSuccess: false, IsCanceled: true);
    }

    public static TurnResult Failed(Exception error)
    {
        return new TurnResult(IsSuccess: false, IsCanceled: false, error);
    }

    /// <summary>
    ///     A turn stopped after a completed round so the run can hand off to a fresh session; neither a success nor
    ///     a cancellation. <paramref name="message" /> is the last committed assistant message.
    /// </summary>
    public static TurnResult HandedOff(ChatMessage message)
    {
        return new TurnResult(IsSuccess: false, IsCanceled: false, AssistantMessage: message) { IsHandedOff = true };
    }
}

/// <summary>
///     Executes a prompt turn over the transcript and chat client.
///     Streams text and dimmed reasoning, collapses reasoning per round, and commits one exchange unit per
///     completed round (assistant message + one tool message holding a result for every call, in call order).
///     On failure/cancel the trailing assistant message is discarded when none of its calls ran; otherwise it is
///     committed with the results that exist and <c>error: not executed</c> for the rest. Every call committed as not
///     executed, on any path, is reported through <see cref="ITurnTerminal.CallNotExecuted" /> once the commit succeeds.
/// </summary>
public class TurnLoop
{
    public const string NotExecutedResult = "error: not executed";
    private readonly IChatClient _chatClient;

    // The agent's unread session-chat messages as a context block, taken when its user message is built; null for none.
    private readonly Func<string?>? _chatBlock;
    private readonly Func<bool>? _handOffAfterRound;

    private readonly Session _session;
    private readonly ITurnTerminal _terminal;
    private readonly ToolInvoker? _toolInvoker;
    private readonly IReadOnlyList<AITool>? _tools;

    /// <param name="toolInvoker">The choke point whose plan-write reports are collected for <see cref="TurnResult.PlanPath" />.</param>
    /// <param name="handOffAfterRound">
    ///     Asked each time a round ends with every call answered, so the model would be
    ///     called again: true stops the turn there, before the next request, with <see cref="TurnResult.HandedOff" />. A
    ///     response without calls ends the turn and never asks. Null never stops.
    /// </param>
    /// <param name="chatBlock">
    ///     Called once as each turn's user message is built: the agent's unread session-chat messages as a
    ///     <c>&lt;cn-context kind="chat"&gt;</c> block, put last before the prompt text, or null when there are none. Null
    ///     adds nothing.
    /// </param>
    public TurnLoop(
        Session session,
        IChatClient chatClient,
        ITurnTerminal terminal,
        IReadOnlyList<AITool>? tools = null,
        ToolInvoker? toolInvoker = null,
        Func<bool>? handOffAfterRound = null,
        Func<string?>? chatBlock = null)
    {
        _toolInvoker = toolInvoker;
        _handOffAfterRound = handOffAfterRound;
        _chatBlock = chatBlock;
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        _tools = tools;
    }

    /// <param name="contextBlocks">
    ///     Per-turn <c>&lt;cn-context&gt;</c> blocks, each put on its own line before the
    ///     prompt text in the one user message; they are persisted with it and never sent as a <c>system</c> message.
    /// </param>
    /// <param name="leadingUnit">
    ///     A complete assistant unit committed right after the user message and before the model is
    ///     called (the user's own <c>Skill</c> call and its result); none when null.
    /// </param>
    public async Task<TurnResult> RunTurnAsync(
        string userPrompt,
        ChatMessage stablePrefix,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? contextBlocks = null,
        AssistantExchangeUnit? leadingUnit = null,
        PromptProvenance? provenance = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userPrompt);
        ArgumentNullException.ThrowIfNull(stablePrefix);

        var options = _tools is { Count: > 0 } ? new ChatOptions { Tools = _tools.ToList() } : null;

        // A new prompt or a hook continuation is a change, so identical calls are counted per turn.
        _toolInvoker?.ResetRepeats();

        // Register turn cancellation for Ctrl+C interception
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var cancelRegistration = _terminal.RegisterTurnCancellation(linkedCts);

        var turn = new TurnProgress();
        Action<string> onPlanWritten = turn.RecordPlan;
        if (_toolInvoker != null)
        {
            _toolInvoker.PlanWritten += onPlanWritten;
        }

        try
        {
            // 1. Commit user message unit; a session-store failure is reported as a turn failure.
            CommitPrompt(userPrompt, contextBlocks, leadingUnit, provenance);

            // 2. Build request: stable prefix held outside transcript, followed by all transcript messages
            var requestMessages = BuildRequest(stablePrefix);
            var streamingResponse = _chatClient.GetStreamingResponseAsync(requestMessages, options, linkedCts.Token);

            await foreach (var update in streamingResponse.WithCancellation(linkedCts.Token))
            {
                if (!HandleUpdate(turn, update, linkedCts.Token))
                {
                    // Leaving the loop disposes the stream, so the function-invoking client sends no next request.
                    break;
                }
            }

            return Complete(turn);
        }
        catch (OperationCanceledException)
        {
            // Keep completed units; commit the trailing round only if some of its calls ran.
            TryCommitIfAnyResult(turn.Round);
            _terminal.WriteLine();
            _terminal.WriteError("Turn canceled.");

            return TurnResult.Canceled();
        }
        catch (Exception ex)
        {
            TryCommitIfAnyResult(turn.Round);
            _terminal.WriteLine();
            _terminal.WriteError($"Error: {ex.Message}");

            return TurnResult.Failed(ex);
        }
        finally
        {
            if (_toolInvoker != null)
            {
                _toolInvoker.PlanWritten -= onPlanWritten;
                _toolInvoker.ClearUncommittedResultSteers();
            }
        }
    }

    /// <summary>
    ///     Commits the user message (the context blocks, each on its own line, then the chat block, before the prompt) and
    ///     the leading unit.
    /// </summary>
    private void CommitPrompt(string userPrompt, IReadOnlyList<string>? contextBlocks, AssistantExchangeUnit? leadingUnit, PromptProvenance? provenance)
    {
        var blocks = contextBlocks ?? [];
        if (_chatBlock?.Invoke() is { } chat)
        {
            blocks = [..blocks, chat];
        }

        var userText = blocks.Count > 0
            ? string.Concat(blocks.Select(block => block + "\n")) + userPrompt
            : userPrompt;

        var userMessage = new ChatMessage(ChatRole.User, userText);
        PromptProvenance.RecordPrompt(userMessage, userText.Length - userPrompt.Length, userPrompt, provenance);
        _session.CommitUserMessage(userMessage);
        if (leadingUnit != null)
        {
            _session.CommitUnit(leadingUnit);
        }
    }

    private List<ChatMessage> BuildRequest(ChatMessage stablePrefix)
    {
        var transcript = _session.Transcript;
        var requestMessages = new List<ChatMessage>(1 + transcript.Count)
        {
            stablePrefix
        };

        requestMessages.AddRange(transcript);

        return requestMessages;
    }

    /// <summary>Applies one streamed update to the turn.</summary>
    /// <returns>False when the turn hands off, so no further update may be read.</returns>
    private bool HandleUpdate(TurnProgress turn, ChatResponseUpdate update, CancellationToken cancellationToken)
    {
        // A rejected attempt: keep what was printed, announce the retry, and drop the round uncommitted.
        if (TryGetDiscardReason(update, out var reason))
        {
            CollapseReasoning(turn.Round);
            if (turn.Round.Text.Length > 0)
            {
                _terminal.WriteLine();
            }

            _terminal.WriteRetry(reason);
            turn.Round = new Round();

            return true;
        }

        // Most updates are text tokens: the role is checked first and nothing is materialized.
        if (update.Role == ChatRole.Tool || HasFunctionResult(update))
        {
            return HandleResults(turn, update, cancellationToken);
        }

        ProcessAssistantUpdate(turn.Round, update);

        return true;
    }

    /// <summary>Records the update's function results and commits the round once every call has its result.</summary>
    /// <returns>False when the committed round hands off.</returns>
    private bool HandleResults(TurnProgress turn, ChatResponseUpdate update, CancellationToken cancellationToken)
    {
        if (update.Contents is { } contents)
        {
            foreach (var result in contents.OfType<FunctionResultContent>())
            {
                turn.Round.Results[result.CallId] = result;
            }
        }

        // Round boundary: every call of the current assistant message has its result.
        if (turn.Round.AllCallsAnswered)
        {
            turn.LastCommitted = CommitRound(turn.Round);
            turn.ToolCalls += turn.Round.Calls.Count;
            turn.ToolRounds++;
            turn.Round = new Round();
            turn.HandOff = _handOffAfterRound?.Invoke() == true;

            // FICC sends one final request without tools after the last permitted round. Count batches, not calls.
            if (!turn.HandOff && !cancellationToken.IsCancellationRequested &&
                _chatClient is FunctionInvokingChatClient client && turn.ToolRounds == client.MaximumIterationsPerRequest)
            {
                _terminal.ToolRoundLimitReached(turn.ToolRounds);
            }
        }

        // A Ctrl+C during a tool arrives as `error: canceled` results; stop before the next round.
        cancellationToken.ThrowIfCancellationRequested();

        return !turn.HandOff;
    }

    /// <summary>The result at the stream's end: handed off, or a success after any pending round is committed.</summary>
    private TurnResult Complete(TurnProgress turn)
    {
        if (turn.HandOff)
        {
            return TurnResult.HandedOff(turn.LastCommitted!) with { ToolCalls = turn.ToolCalls };
        }

        // Stream end: commit any pending round (missing results → not executed) and the final message.
        if (turn.Round.HasUpdates || turn.LastCommitted == null)
        {
            turn.LastCommitted = CommitRound(turn.Round);
        }

        return TurnResult.Success(turn.LastCommitted) with { PlanPath = turn.PlanPath, ToolCalls = turn.ToolCalls };
    }

    private static bool HasFunctionResult(ChatResponseUpdate update)
    {
        if (update.Contents is not { } contents)
        {
            return false;
        }

        foreach (var content in contents)
        {
            if (content is FunctionResultContent)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetDiscardReason(ChatResponseUpdate update, out string reason)
    {
        reason = string.Empty;

        if (update.AdditionalProperties == null || !update.AdditionalProperties.ContainsKey(RepairChatClient.DiscardKey))
        {
            return false;
        }

        reason = update.AdditionalProperties.TryGetValue(RepairChatClient.RetryReasonKey, out var value) && value is string text ? text : "malformed tool call";

        return true;
    }

    private void ProcessAssistantUpdate(Round round, ChatResponseUpdate update)
    {
        round.HasUpdates = true;
        round.MessageId ??= update.MessageId;

        if (update.AdditionalProperties != null &&
            update.AdditionalProperties.TryGetValue("cn.origin", out var originValue) &&
            originValue is string origin)
        {
            round.Origin ??= origin;
        }

        if (update.Contents != null && update.Contents.Count > 0)
        {
            foreach (var content in update.Contents)
            {
                ProcessContent(round, content);
            }
        }
        else if (!string.IsNullOrEmpty(update.Text))
        {
            CollapseReasoning(round);
            AppendText(round, update.Text);
        }
    }

    private void ProcessContent(Round round, AIContent content)
    {
        switch (content)
        {
            case TextReasoningContent reasoning:
                AppendReasoning(round, reasoning);

                break;

            case TextContent text:
                CollapseReasoning(round);
                if (!string.IsNullOrEmpty(text.Text))
                {
                    AppendText(round, text.Text);
                }

                break;

            case FunctionCallContent call:
                CollapseReasoning(round);
                round.Calls.Add(call);

                break;
        }
    }

    /// <summary>Starts the reasoning timer on the round's first reasoning, then streams its text and keeps its first protected data.</summary>
    private void AppendReasoning(Round round, TextReasoningContent reasoning)
    {
        if (!round.HasReasoning)
        {
            round.HasReasoning = true;
            round.ReasoningStopwatch.Restart();
        }

        if (!string.IsNullOrEmpty(reasoning.Text))
        {
            round.Reasoning.Append(reasoning.Text);
            _terminal.WriteReasoningDelta(reasoning.Text);
        }

        if (reasoning.ProtectedData != null)
        {
            round.ProtectedReasoning ??= reasoning.ProtectedData;
        }
    }

    private void AppendText(Round round, string text)
    {
        round.Text.Append(text);
        _terminal.Write(text);
    }

    private void CollapseReasoning(Round round)
    {
        if (round.HasReasoning && !round.ReasoningCollapsed)
        {
            round.ReasoningCollapsed = true;
            _terminal.CollapseReasoning(round.ReasoningStopwatch.Elapsed);
        }
    }

    /// <summary>
    ///     Catch-path commit: a session-store failure here is reported, never rethrown out of the handler.
    /// </summary>
    private void TryCommitIfAnyResult(Round round)
    {
        try
        {
            CommitIfAnyResult(round);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _terminal.WriteError($"Error: cannot save the session: {ex.Message}");
        }
    }

    private void CommitIfAnyResult(Round round)
    {
        if (round.Calls.Count > 0 && round.Calls.Any(c => round.Results.ContainsKey(c.CallId)))
        {
            CommitRound(round);
        }
    }

    /// <summary>
    ///     Builds the round's assistant message and tool-results message and commits them as one unit.
    /// </summary>
    private ChatMessage CommitRound(Round round)
    {
        CollapseReasoning(round);
        _terminal.WriteLine();

        var assistantContents = new List<AIContent>();

        if (round.Reasoning.Length > 0 || round.ProtectedReasoning != null)
        {
            assistantContents.Add(new TextReasoningContent(round.Reasoning.ToString())
            {
                ProtectedData = round.ProtectedReasoning
            });
        }

        if (round.Text.Length > 0)
        {
            assistantContents.Add(new TextContent(round.Text.ToString()));
        }

        var committedCalls = round.Calls.Select(NormalizeCommittedCall).ToList();
        assistantContents.AddRange(committedCalls);

        var assistantMessage = new ChatMessage(ChatRole.Assistant, assistantContents)
        {
            MessageId = round.MessageId
        };

        if (!string.IsNullOrEmpty(round.Origin))
        {
            assistantMessage.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            assistantMessage.AdditionalProperties["cn.origin"] = round.Origin;
        }

        IReadOnlyList<ChatMessage>? functionResults = null;
        var notExecuted = committedCalls.Where(call => !round.Results.ContainsKey(call.CallId)).ToList();
        if (committedCalls.Count > 0)
        {
            var resultContents = committedCalls
                .Select(call => round.Results.TryGetValue(call.CallId, out var result)
                    ? NormalizeCommittedResult(result)
                    : new FunctionResultContent(call.CallId, NotExecutedResult))
                .Cast<AIContent>()
                .ToList();

            var toolMessage = new ChatMessage(ChatRole.Tool, resultContents);
            if (_toolInvoker != null)
            {
                var resultIds = committedCalls.Where(call => round.Results.ContainsKey(call.CallId)).Select(call => call.CallId);
                PromptProvenance.RecordSteers(toolMessage, _toolInvoker.TakeResultSteers(resultIds));
            }

            functionResults = [toolMessage];
        }

        _session.CommitAssistantExchange(assistantMessage, functionResults);

        // Before ResponseCompleted, so the round's response is still the open one when its not-executed calls report.
        foreach (var call in notExecuted)
        {
            _terminal.CallNotExecuted(call);
        }

        _terminal.ResponseCompleted(round.Text.ToString(), round.Reasoning.Length > 0 ? round.Reasoning.ToString() : null);

        return assistantMessage;
    }

    /// <summary>
    ///     Normalizes a committed tool call's arguments for history, persistence and replay: accepted JSON-shaped values
    ///     become detached <see cref="System.Text.Json.JsonElement" /> values, and any rejected non-JSON CLR value becomes
    ///     the deterministic <c>{"$unsupportedType":"…"}</c> placeholder without calling <c>ToString()</c>, preserving
    ///     valid siblings and call metadata. Runs only at round commit, never before tool validation/invocation.
    /// </summary>
    private static FunctionCallContent NormalizeCommittedCall(FunctionCallContent call)
    {
        return new FunctionCallContent(
            call.CallId,
            call.Name,
            MeaiJson.NormalizeArguments(call.Arguments, allowUnsupportedPlaceholder: true))
        {
            InformationalOnly = call.InformationalOnly,
            RawRepresentation = call.RawRepresentation,
            AdditionalProperties = NormalizeAdditionalProperties(call.AdditionalProperties)
        };
    }

    /// <summary>Normalizes a committed tool result for persistence while keeping string results untouched.</summary>
    private static FunctionResultContent NormalizeCommittedResult(FunctionResultContent result)
    {
        if (MeaiJson.IsNormalizedValue(result.Result) && !AdditionalPropertiesNeedNormalization(result.AdditionalProperties))
        {
            return result;
        }

        return new FunctionResultContent(
            result.CallId,
            MeaiJson.NormalizeValue(result.Result, allowUnsupportedPlaceholder: true))
        {
            AdditionalProperties = NormalizeAdditionalProperties(result.AdditionalProperties)
        };
    }

    private static bool AdditionalPropertiesNeedNormalization(AdditionalPropertiesDictionary? properties)
    {
        if (properties is null)
        {
            return false;
        }

        foreach (var (_, value) in properties)
        {
            if (!MeaiJson.IsNormalizedValue(value))
            {
                return true;
            }
        }

        return false;
    }

    private static AdditionalPropertiesDictionary? NormalizeAdditionalProperties(AdditionalPropertiesDictionary? properties)
    {
        if (properties is null)
        {
            return null;
        }

        var normalized = new AdditionalPropertiesDictionary();
        foreach (var (key, value) in properties)
        {
            normalized[key] = MeaiJson.NormalizeValue(value, allowUnsupportedPlaceholder: true);
        }

        return normalized;
    }

    /// <summary>
    ///     Accumulates one round: the assistant message's content and the results for its calls.
    /// </summary>
    private sealed class Round
    {
        public readonly List<FunctionCallContent> Calls = new();
        public readonly StringBuilder Reasoning = new();
        public readonly Stopwatch ReasoningStopwatch = new();
        public readonly Dictionary<string, FunctionResultContent> Results = new(StringComparer.Ordinal);
        public readonly StringBuilder Text = new();
        public bool HasReasoning;
        public bool HasUpdates;
        public string? MessageId;
        public string? Origin;
        public string? ProtectedReasoning;
        public bool ReasoningCollapsed;

        public bool AllCallsAnswered => Calls.Count > 0 && Calls.All(c => Results.ContainsKey(c.CallId));
    }

    /// <summary>
    ///     The progress of one turn: the open round, the last committed assistant message, the tool calls committed with
    ///     every call answered, whether to hand off, and the last plan written (a tool may report it from another thread).
    /// </summary>
    private sealed class TurnProgress
    {
        private string? _planPath;

        public bool HandOff { get; set; }

        public ChatMessage? LastCommitted { get; set; }

        public Round Round { get; set; } = new();

        public int ToolCalls { get; set; }

        public int ToolRounds { get; set; }

        /// <summary>The last plan written during this turn wins.</summary>
        public string? PlanPath => Volatile.Read(ref _planPath);

        public void RecordPlan(string path)
        {
            Volatile.Write(ref _planPath, path);
        }
    }
}
