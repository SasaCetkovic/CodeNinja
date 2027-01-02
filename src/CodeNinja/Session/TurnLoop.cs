using System.Diagnostics;
using System.Text;
using CodeNinja.Providers;
using CodeNinja.Tools;
using Microsoft.Extensions.AI;

namespace CodeNinja.Session;

public record TurnResult(bool IsSuccess, bool IsCanceled, Exception? Error = null, ChatMessage? AssistantMessage = null)
{
    public bool IsHandedOff { get; init; }

    public string? PlanPath { get; init; }

    /// <summary>The goal stall check counts only fully answered rounds so skipped calls cannot signal progress.</summary>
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

    public static TurnResult HandedOff(ChatMessage message)
    {
        return new TurnResult(IsSuccess: false, IsCanceled: false, AssistantMessage: message) { IsHandedOff = true };
    }
}

/// <summary>
///     Once a tool has run, its effects must survive cancellation in the transcript. Replay requires a result for
///     every call, including calls that never ran.
/// </summary>
public class TurnLoop
{
    public const string NotExecutedResult = "error: not executed";
    private readonly IChatClient _chatClient;

    private readonly Func<string?>? _chatBlock;
    private readonly Func<bool>? _handOffAfterRound;

    private readonly Session _session;
    private readonly ITurnTerminal _terminal;
    private readonly ToolInvoker? _toolInvoker;
    private readonly IReadOnlyList<AITool>? _tools;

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

    // A queued prompt is delivered when recorded, even if the request or the rest of the turn fails.
    internal Action? PromptCommitted { get; set; }

    // An interactive operator turn can own cancellation across several streams and a delegated-work join.
    internal CancellationTokenSource? CancellationOwner { get; set; }

    /// <summary>Keep per-turn context in the user message so the cached system prefix stays unchanged.</summary>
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

        using var running = _session.Store?.BeginTurn();
        // A new prompt or a hook continuation is a change, so identical calls are counted per turn.
        _toolInvoker?.ResetRepeats();

        using var localCancellation = CancellationOwner == null ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        var linkedCts = CancellationOwner ?? localCancellation!;
        TurnResult result;
        var turn = new TurnProgress();
        Action<string> onPlanWritten = turn.RecordPlan;
        if (_toolInvoker != null)
        {
            _toolInvoker.PlanWritten += onPlanWritten;
        }

        try
        {
            using var cancelRegistration = CancellationOwner == null ? _terminal.RegisterTurnCancellation(linkedCts) : null;
            linkedCts.Token.ThrowIfCancellationRequested();
            CommitPrompt(userPrompt, contextBlocks, leadingUnit, provenance);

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

            // An iterator may end normally after Ctrl+C. Don't report success and run queued follow-ups.
            linkedCts.Token.ThrowIfCancellationRequested();

            result = Complete(turn);
        }
        catch (Exception ex) when (ex is OperationCanceledException || linkedCts.IsCancellationRequested)
        {
            TryCommitIfAnyResult(turn.Round);
            _terminal.WriteLine();
            _terminal.WriteError("Turn canceled.");

            return TurnResult.Canceled();
        }
        catch (Exception ex)
        {
            TryCommitIfAnyResult(turn.Round);
            _terminal.WriteLine();
            _terminal.WriteError($"Error: {ContextOverflow.FailureMessage(ex)}");

            return TurnResult.Failed(ex);
        }
        finally
        {
            if (_toolInvoker != null)
            {
                _toolInvoker.PlanWritten -= onPlanWritten;
                _toolInvoker.RestoreUncommittedResultSteers();
                _session.Archive?.DiscardPending();
            }
        }

        return CheckFinalCancellation(result, linkedCts.Token);
    }

    // The operator can hold the Ctrl+C registration across streams. Check again after unregistering;
    // the round is already saved and must not go through the partial-commit path again.
    internal TurnResult CheckFinalCancellation(TurnResult result, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            // A cancellation during the final commit can leave a complete-looking reply. It isn't a cut point.
            try
            {
                _session.Store?.AppendTurnInterrupted();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _terminal.WriteError($"Error: cannot save the interruption: {ex.Message}");
            }

            _terminal.WriteError("Turn canceled.");

            return TurnResult.Canceled();
        }

        return result;
    }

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
        PromptCommitted?.Invoke();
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

    private bool HandleUpdate(TurnProgress turn, ChatResponseUpdate update, CancellationToken cancellationToken)
    {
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

    private bool HandleResults(TurnProgress turn, ChatResponseUpdate update, CancellationToken cancellationToken)
    {
        if (update.Contents is { } contents)
        {
            foreach (var result in contents.OfType<FunctionResultContent>())
            {
                turn.Round.Results[result.CallId] = result;
            }
        }

        if (turn.Round.AllCallsAnswered)
        {
            turn.LastCommitted = CommitRound(turn.Round, cancellationToken.IsCancellationRequested ? null : turn.ToolRounds + 1);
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

    private TurnResult Complete(TurnProgress turn)
    {
        if (turn.HandOff)
        {
            return TurnResult.HandedOff(turn.LastCommitted!) with { ToolCalls = turn.ToolCalls };
        }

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

    /// <summary>A save error must not mask the original failure or cancellation.</summary>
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
        if (!round.Committed && round.Calls.Any(c => round.Results.ContainsKey(c.CallId)))
        {
            CommitRound(round);
        }
    }

    private ChatMessage CommitRound(Round round, int? completedToolRound = null)
    {
        CollapseReasoning(round);
        var text = round.Text.ToString();
        // Tool-free notes requests deliberately bypass RepairChatClient. Don't save an empty answer there either.
        if (round.Calls.Count == 0 && string.IsNullOrWhiteSpace(text))
        {
            throw new TurnFailureException("Provider returned an empty reply (no visible text or tool calls).");
        }

        _terminal.WriteLine();
        var assistantContents = new List<AIContent>();

        if (round.Reasoning.Length > 0 || round.ProtectedReasoning != null)
        {
            assistantContents.Add(new TextReasoningContent(round.Reasoning.ToString())
            {
                ProtectedData = round.ProtectedReasoning
            });
        }

        if (text.Length > 0)
        {
            assistantContents.Add(new TextContent(text));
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

        Action? commitSteers = null;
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
                var prepared = _toolInvoker.PrepareResultSteers(resultIds);
                PromptProvenance.RecordSteers(toolMessage, prepared.Inputs);
                commitSteers = prepared.Commit;
            }

            if (completedToolRound is { } number)
            {
                _session.Archive?.PrepareBatch(committedCalls, toolMessage);
                _chatClient.GetService<ModelMeterChatClient>()?.Capture(_session, number, round.Results[committedCalls[^1].CallId], toolMessage);
            }

            functionResults = [toolMessage];
        }

        _session.CommitAssistantExchange(assistantMessage, functionResults);
        // If a callback fails, the catch path must not save the same tool calls a second time.
        round.Committed = true;
        commitSteers?.Invoke();
        _session.Archive?.IndexCommitted();

        // Before ResponseCompleted, so the round's response is still the open one when its not-executed calls report.
        foreach (var call in notExecuted)
        {
            _terminal.CallNotExecuted(call);
        }

        _terminal.ResponseCompleted(text, round.Reasoning.Length > 0 ? round.Reasoning.ToString() : null);

        return assistantMessage;
    }

    /// <summary>
    ///     Substitute placeholders only at commit. Tool validation must see the original arguments, and replay
    ///     needs a serializable record even when a tool rejected a non-JSON value.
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

    private sealed class Round
    {
        public readonly List<FunctionCallContent> Calls = new();
        public readonly StringBuilder Reasoning = new();
        public readonly Stopwatch ReasoningStopwatch = new();
        public readonly Dictionary<string, FunctionResultContent> Results = new(StringComparer.Ordinal);
        public readonly StringBuilder Text = new();
        public bool Committed;
        public bool HasReasoning;
        public bool HasUpdates;
        public string? MessageId;
        public string? Origin;
        public string? ProtectedReasoning;
        public bool ReasoningCollapsed;

        public bool AllCallsAnswered => Calls.Count > 0 && Calls.All(c => Results.ContainsKey(c.CallId));
    }

    private sealed class TurnProgress
    {
        private string? _planPath;

        public bool HandOff { get; set; }

        public ChatMessage? LastCommitted { get; set; }

        public Round Round { get; set; } = new();

        public int ToolCalls { get; set; }

        public int ToolRounds { get; set; }

        // A tool may report the plan from another thread.
        public string? PlanPath => Volatile.Read(ref _planPath);

        public void RecordPlan(string path)
        {
            Volatile.Write(ref _planPath, path);
        }
    }
}
