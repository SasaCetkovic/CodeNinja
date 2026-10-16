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
    ///     Full path of the last plan the turn wrote in plan mode (FR17); set only on a successful turn.
    /// </summary>
    public string? PlanPath { get; init; }

    /// <summary>
    ///     The tool calls of the turn's rounds that were committed with every call answered (a goal's stall check reads
    ///     it); calls committed as not executed are not counted. Set on a successful or handed-off turn.
    /// </summary>
    public int ToolCalls { get; init; }

    public static TurnResult Success(ChatMessage message)
    {
        return new TurnResult(true, false, null, message);
    }

    public static TurnResult Canceled()
    {
        return new TurnResult(false, true);
    }

    public static TurnResult Failed(Exception error)
    {
        return new TurnResult(false, false, error);
    }

    /// <summary>
    ///     A turn stopped after a completed round so the run can hand off to a fresh session (FR28); neither a success nor
    ///     a cancellation. <paramref name="message" /> is the last committed assistant message.
    /// </summary>
    public static TurnResult HandedOff(ChatMessage message)
    {
        return new TurnResult(false, false, null, message) { IsHandedOff = true };
    }
}

/// <summary>
///     Executes a prompt turn over the transcript and chat client (AD-2, AD-5).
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
    private readonly Func<bool>? _handOffAfterRound;

    private readonly Session _session;
    private readonly ITurnTerminal _terminal;
    private readonly ToolInvoker? _toolInvoker;
    private readonly IReadOnlyList<AITool>? _tools;

    /// <param name="toolInvoker">The choke point whose plan-write reports are collected for <see cref="TurnResult.PlanPath" />.</param>
    /// <param name="handOffAfterRound">
    ///     Asked each time a round ends with every call answered, so the model would be
    ///     called again: true stops the turn there, before the next request, with <see cref="TurnResult.HandedOff" />. A
    ///     response without calls ends the turn and never asks. Null never stops (FR28).
    /// </param>
    public TurnLoop(
        Session session,
        IChatClient chatClient,
        ITurnTerminal terminal,
        IReadOnlyList<AITool>? tools = null,
        ToolInvoker? toolInvoker = null,
        Func<bool>? handOffAfterRound = null)
    {
        _toolInvoker = toolInvoker;
        _handOffAfterRound = handOffAfterRound;
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _chatClient = chatClient ?? throw new ArgumentNullException(nameof(chatClient));
        _terminal = terminal ?? throw new ArgumentNullException(nameof(terminal));
        _tools = tools;
    }

    /// <param name="contextBlocks">
    ///     Per-turn <c>&lt;cn-context&gt;</c> blocks (AD-5), each put on its own line before the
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
        AssistantExchangeUnit? leadingUnit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userPrompt);
        ArgumentNullException.ThrowIfNull(stablePrefix);

        var options = _tools is { Count: > 0 } ? new ChatOptions { Tools = _tools.ToList() } : null;

        // A new prompt or a hook continuation is a change, so identical calls are counted per turn (FR29).
        _toolInvoker?.ResetRepeats();

        // Register turn cancellation for Ctrl+C interception (AC)
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var cancelRegistration = _terminal.RegisterTurnCancellation(linkedCts);

        var round = new Round();
        ChatMessage? lastCommitted = null;
        var handOff = false;
        var toolCalls = 0;

        // The last plan written during this turn wins.
        string? planPath = null;
        Action<string> onPlanWritten = path => Volatile.Write(ref planPath, path);
        if (_toolInvoker != null)
        {
            _toolInvoker.PlanWritten += onPlanWritten;
        }

        try
        {
            // 1. Commit user message unit (AD-2); a session-store failure is reported as a turn failure.
            var userText = contextBlocks is { Count: > 0 }
                ? string.Concat(contextBlocks.Select(block => block + "\n")) + userPrompt
                : userPrompt;

            var userMessage = new ChatMessage(ChatRole.User, userText);
            _session.CommitUserMessage(userMessage);
            if (leadingUnit != null)
            {
                _session.CommitUnit(leadingUnit);
            }

            // 2. Build request: stable prefix held outside transcript, followed by all transcript messages (AD-5)
            var transcript = _session.Transcript;
            var requestMessages = new List<ChatMessage>(1 + transcript.Count)
            {
                stablePrefix
            };

            requestMessages.AddRange(transcript);

            var streamingResponse = _chatClient.GetStreamingResponseAsync(requestMessages, options, linkedCts.Token);

            await foreach (var update in streamingResponse.WithCancellation(linkedCts.Token))
            {
                // A rejected attempt: keep what was printed, announce the retry, and drop the round uncommitted.
                if (TryGetDiscardReason(update, out var reason))
                {
                    CollapseReasoning(round);
                    if (round.Text.Length > 0)
                    {
                        _terminal.WriteLine();
                    }

                    _terminal.WriteRetry(reason);
                    round = new Round();

                    continue;
                }

                // Most updates are text tokens: the role is checked first and nothing is materialized.
                if (update.Role == ChatRole.Tool || HasFunctionResult(update))
                {
                    if (update.Contents is { } contents)
                    {
                        foreach (var content in contents)
                        {
                            if (content is FunctionResultContent frc)
                            {
                                round.Results[frc.CallId] = frc;
                            }
                        }
                    }

                    // Round boundary: every call of the current assistant message has its result.
                    if (round.AllCallsAnswered)
                    {
                        lastCommitted = CommitRound(round);
                        toolCalls += round.Calls.Count;
                        round = new Round();
                        handOff = _handOffAfterRound?.Invoke() == true;
                    }

                    // A Ctrl+C during a tool arrives as `error: canceled` results; stop before the next round.
                    linkedCts.Token.ThrowIfCancellationRequested();

                    if (handOff)

                        // Leaving the loop disposes the stream, so the function-invoking client sends no next request.
                    {
                        break;
                    }

                    continue;
                }

                ProcessAssistantUpdate(round, update);
            }

            if (handOff)
            {
                return TurnResult.HandedOff(lastCommitted!) with { ToolCalls = toolCalls };
            }

            // Stream end: commit any pending round (missing results → not executed) and the final message.
            if (round.HasUpdates || lastCommitted == null)
            {
                lastCommitted = CommitRound(round);
            }

            return TurnResult.Success(lastCommitted) with { PlanPath = Volatile.Read(ref planPath), ToolCalls = toolCalls };
        }
        catch (OperationCanceledException)
        {
            // Keep completed units; commit the trailing round only if some of its calls ran (AD-2).
            TryCommitIfAnyResult(round);
            _terminal.WriteLine();
            _terminal.WriteError("Turn canceled.");

            return TurnResult.Canceled();
        }
        catch (Exception ex)
        {
            TryCommitIfAnyResult(round);
            _terminal.WriteLine();
            _terminal.WriteError($"Error: {ex.Message}");

            return TurnResult.Failed(ex);
        }
        finally
        {
            if (_toolInvoker != null)
            {
                _toolInvoker.PlanWritten -= onPlanWritten;
            }
        }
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

        reason = update.AdditionalProperties.TryGetValue(RepairChatClient.RetryReasonKey, out var value) && value is string s ? s : "malformed tool call";

        return true;
    }

    private void ProcessAssistantUpdate(Round round, ChatResponseUpdate update)
    {
        round.HasUpdates = true;
        round.MessageId ??= update.MessageId;

        if (update.AdditionalProperties != null &&
            update.AdditionalProperties.TryGetValue("cn.origin", out var originObj) &&
            originObj is string originStr)
        {
            round.Origin ??= originStr;
        }

        if (update.Contents != null && update.Contents.Count > 0)
        {
            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case TextReasoningContent trc:
                        if (!round.HasReasoning)
                        {
                            round.HasReasoning = true;
                            round.ReasoningStopwatch.Restart();
                        }

                        if (!string.IsNullOrEmpty(trc.Text))
                        {
                            round.Reasoning.Append(trc.Text);
                            _terminal.WriteReasoningDelta(trc.Text);
                        }

                        if (trc.ProtectedData != null)
                        {
                            round.ProtectedReasoning ??= trc.ProtectedData;
                        }

                        break;

                    case TextContent tc:
                        CollapseReasoning(round);
                        if (!string.IsNullOrEmpty(tc.Text))
                        {
                            round.Text.Append(tc.Text);
                            _terminal.Write(tc.Text);
                        }

                        break;

                    case FunctionCallContent fcc:
                        CollapseReasoning(round);
                        round.Calls.Add(fcc);

                        break;
                }
            }
        }
        else if (!string.IsNullOrEmpty(update.Text))
        {
            CollapseReasoning(round);
            round.Text.Append(update.Text);
            _terminal.Write(update.Text);
        }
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
    ///     Builds the round's assistant message and tool-results message and commits them as one unit (AD-2).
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

        assistantContents.AddRange(round.Calls);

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
        var notExecuted = round.Calls.Where(call => !round.Results.ContainsKey(call.CallId)).ToList();
        if (round.Calls.Count > 0)
        {
            var resultContents = round.Calls
                .Select(call => round.Results.TryGetValue(call.CallId, out var frc)
                    ? frc
                    : new FunctionResultContent(call.CallId, NotExecutedResult))
                .Cast<AIContent>()
                .ToList();

            functionResults = [new ChatMessage(ChatRole.Tool, resultContents)];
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
}
