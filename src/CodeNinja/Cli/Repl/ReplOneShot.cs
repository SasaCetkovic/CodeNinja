using System.Globalization;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    /// <summary>The effective <c>context.handoffPercent</c>: the setting, or its default.</summary>
    private int HandoffPercent => _settings.Context?.HandoffPercent ?? ContextSettings.DefaultHandoffPercent;

    /// <summary>
    ///     Executes a single one-shot prompt turn over <see cref="TurnLoop" />, persisting the exchange
    ///     units to <see cref="SessionStore" />.
    ///     Returns 0 on success (with the final answer delivered to stdout via terminal) or 1 on turn failure/cancellation.
    ///     With <c>--output-format jsonl</c>, the event stream starts here and ends with exactly one <c>result</c> or
    ///     <c>error</c>, also when an exception escapes. A run whose context fills up hands off to a fresh session and
    ///     continues there; the stream's tool events follow it. A prompt whose command word is <c>/goal</c> sets the
    ///     goal and runs it to its end; a missing, clear-word or too-long condition returns 2 before the stream starts.
    ///     The root is never woken by the session chat, and the answer, <c>result</c> or <c>error</c> comes only once every
    ///     child's wake run has ended.
    /// </summary>
    public async Task<int> RunOneShotAsync(string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        using var logScope = _logger.BeginScope(_logContext);
        var trimmedPrompt = prompt.Trim();

        // A one-shot run's claude children run in print mode; with agents.claude.interactive on, a note says so.
        DecideInteractiveClaude(interactiveRepl: false);

        // /goal is the only command a one-shot prompt can be; every other prompt is sent as typed.
        if (!TryReadOneShotGoal(trimmedPrompt, out var goal, out var goalError))
        {
            _terminal.WriteError(goalError);

            return 2;
        }

        var jsonLines = JsonLines;

        if (jsonLines == null)
        {
            return await RunOneShotCoreAsync(trimmedPrompt, goal, null, null, cancellationToken);
        }

        jsonLines.Start(Session.SessionId, CurrentProfileName, Mode);
        Action<ToolCallStarted> onStarted = call => jsonLines.ToolCallStarted(call);
        Action<ToolCallCompleted> onCompleted = call => jsonLines.ToolCallCompleted(call);
        var invoker = ToolInvoker;
        invoker.CallStarted += onStarted;
        invoker.CallCompleted += onCompleted;

        // A handoff binds a fresh session with its own tool invoker; the stream moves to it.
        void FollowToolInvoker()
        {
            invoker.CallStarted -= onStarted;
            invoker.CallCompleted -= onCompleted;
            invoker = ToolInvoker;
            invoker.CallStarted += onStarted;
            invoker.CallCompleted += onCompleted;
        }

        try
        {
            return await RunOneShotCoreAsync(trimmedPrompt, goal, jsonLines, FollowToolInvoker, cancellationToken);
        }
        catch (Exception ex)
        {
            // The stream is closed already when the run ended normally; this only covers an escaping exception.
            var canceled = ex is OperationCanceledException;
            jsonLines.Error(canceled ? "Turn canceled." : ex.Message, canceled);

            throw;
        }
        finally
        {
            invoker.CallStarted -= onStarted;
            invoker.CallCompleted -= onCompleted;
        }
    }

    /// <summary>
    ///     The one-shot run: the prompt's turn and its Stop hooks, then, while a turn stops for a handoff or fails as too
    ///     long, an automatic handoff and <see cref="Handoff.ContinuePrompt" /> in the fresh session, which follows the same
    ///     rules. The last turn's answer is delivered. A turn stops for a handoff only while the run has made fewer
    ///     than <c>context.maxHandoffs</c>, so at the limit it continues in the current session; a too-long rejection at
    ///     the limit ends the run with code 1. While a goal is active (set here or restored by <c>--resume</c>), each
    ///     successful turn that did not hand off is checked, and a not-met verdict continues the run; an achieved goal
    ///     delivers the last turn's answer, an impossible or paused one ends the run with code 1.
    /// </summary>
    /// <param name="goalCondition">The condition of a <c>/goal</c> prompt, which is then the prompt; null for any other.</param>
    /// <param name="onSessionSwitched">Called after each handoff, once the fresh session is bound.</param>
    private async Task<int> RunOneShotCoreAsync(
        string trimmedPrompt,
        string? goalCondition,
        JsonLinesOutput? jsonLines,
        Action? onSessionSwitched,
        CancellationToken cancellationToken)
    {
        using (var activity = _terminal.BeginActivity())
        {
            await EnsureSessionStartAsync("startup", cancellationToken);

            var prompt = trimmedPrompt;
            if (goalCondition != null)
            {
                SetGoal(goalCondition);
                prompt = goalCondition;
            }

            var promptHookResult = await RunUserPromptSubmitHookAsync(prompt, cancellationToken);
            if (promptHookResult.IsBlocked)
            {
                jsonLines?.Error(PromptBlockReason(promptHookResult), canceled: false);

                return 1;
            }

            var skillHint = await SkillHintAsync(prompt, cancellationToken);
            var contextBlocks = PrepareTurnContextBlocks(promptHookResult, GoalDirectiveBlock(goalCondition), skillHint);

            var maxHandoffs = _settings.Context?.MaxHandoffs ?? ContextSettings.DefaultMaxHandoffs;
            var run = new OneShotRun(jsonLines, onSessionSwitched, maxHandoffs)
            {
                Prompt = prompt,
                ContextBlocks = contextBlocks,
                Provenance = goalCondition == null ? null : PromptProvenance.FromEditor(trimmedPrompt)
            };
            TurnResult? result;

            // Only a one-shot run's turns, Stop-hook continuations included, stop for a handoff, and only below the limit.
            _handOffAfterRound = () => run.Handoffs < run.MaxHandoffs && IsOverHandoffPercent();

            BeginRootRun();
            try
            {
                result = await RunOneShotTurnsAsync(run, cancellationToken);
            }
            finally
            {
                _handOffAfterRound = null;
                EndRootRun();
            }

            // A run that ended early has waited for the wake runs, printed its error and closed the stream.
            if (result == null)
            {
                return 1;
            }

            // The answer comes once every wake run has ended; a Ctrl+C that canceled them ends the run as canceled.
            if (await WaitForChildWakeRunsAsync())
            {
                _terminal.WriteError("Turn canceled.");
                EndOneShotRun(run, "the turn was canceled", "Turn canceled.", canceled: true);

                return 1;
            }

            activity.Dispose();

            return FinishOneShotRun(run, result);
        }
    }

    /// <summary>
    ///     The run's turns and their Stop hooks, each followed by the goal check, or by an automatic handoff when it stopped
    ///     for one or was rejected as too long: the last turn's result, or null when the run ended early with code 1.
    /// </summary>
    private async Task<TurnResult?> RunOneShotTurnsAsync(OneShotRun run, CancellationToken cancellationToken)
    {
        while (true)
        {
            var result = await RootTurnLoop(_handOffAfterRound).RunTurnAsync(run.Prompt, _currentPrefix, cancellationToken, run.ContextBlocks,
                provenance: run.Provenance);
            result = await HandleStopHooksAsync(result, cancellationToken);

            var tooLong = !result.IsSuccess && !result.IsCanceled && ContextOverflow.IsContextTooLong(result.Error);

            if (!result.IsHandedOff && !tooLong)
            {
                if (!await ContinueTowardGoalAsync(run, result, cancellationToken))
                {
                    return result;
                }
            }
            else if (!await HandOffOneShotAsync(run, result, tooLong, cancellationToken))
            {
                return null;
            }
        }
    }

    /// <summary>
    ///     After a turn that did not hand off, while a goal is active: a failed turn pauses it, and a successful one is
    ///     checked. True when a not-met verdict continues the run, with the check's reason as the next prompt.
    /// </summary>
    private async Task<bool> ContinueTowardGoalAsync(OneShotRun run, TurnResult result, CancellationToken cancellationToken)
    {
        if (_goal is null)
        {
            return false;
        }

        if (!result.IsSuccess)
        {
            PauseGoal(TurnPause(result));

            return false;
        }

        var goalStep = await CheckGoalAsync(result.ToolCalls, cancellationToken);
        run.LastGoalStep = goalStep;

        if (goalStep.Kind != GoalStepKind.Continue)
        {
            return false;
        }

        // Like a Stop continuation: no UserPromptSubmit hook and no skill hint.
        run.Prompt = GoalCheck.ContinuationPrompt(goalStep.Text);
        run.ContextBlocks = GoalContinuationBlocks();
        run.Provenance = PromptProvenance.Synthetic("goal-continuation");

        return true;
    }

    /// <summary>
    ///     After a turn that stopped for a handoff or was rejected as too long: hands off to a fresh session, whose next
    ///     prompt is <see cref="Handoff.ContinuePrompt" />. False when the run ends instead with code 1: at the limit, or
    ///     when the handoff was canceled or failed.
    /// </summary>
    private async Task<bool> HandOffOneShotAsync(OneShotRun run, TurnResult result, bool tooLong, CancellationToken cancellationToken)
    {
        // Only a too-long rejection gets here at the limit: the threshold no longer stops a turn there.
        if (run.Handoffs >= run.MaxHandoffs)
        {
            var message = string.Create(
                CultureInfo.InvariantCulture,
                $"the run reached context.maxHandoffs ({run.MaxHandoffs}) and cannot hand off again");

            _terminal.WriteError("Error: " + message);
            await WaitForChildWakeRunsAsync();
            EndOneShotRun(run, TurnPause(result), message, canceled: false);

            return false;
        }

        run.Handoffs++;

        if (tooLong)
        {
            // Text the rejected response streamed was never committed, so it gets no assistant event.
            run.JsonLines?.ResponseDiscarded();
        }

        // The notes request carries the same transcript, so it is skipped when the context is already full.
        var outcome = await AutoHandoffAsync(tooLong || IsContextFull(), run.JsonLines, cancellationToken);

        if (outcome.Canceled)
        {
            await WaitForChildWakeRunsAsync();
            EndOneShotRun(run, "the turn was canceled", "Handoff canceled.", canceled: true);

            return false;
        }

        if (!outcome.Continued)
        {
            await WaitForChildWakeRunsAsync();
            EndOneShotRun(run, "the turn failed", outcome.Failure ?? "Handoff failed.", canceled: false);

            return false;
        }

        run.OnSessionSwitched?.Invoke();

        // No UserPromptSubmit hook and no skill hint: the blocks are the mode, the handoff and SessionStart's.
        run.Prompt = Handoff.ContinuePrompt;
        run.ContextBlocks = PrepareTurnContextBlocks();
        run.Provenance = PromptProvenance.Synthetic("handoff-continuation");

        return true;
    }

    /// <summary>Ends the run early: an active goal pauses with <paramref name="pause" />, and the stream ends with <paramref name="error" />.</summary>
    private void EndOneShotRun(OneShotRun run, string pause, string error, bool canceled)
    {
        if (_goal != null)
        {
            PauseGoal(pause);
        }

        run.JsonLines?.Error(error, canceled);
    }

    /// <summary>
    ///     The end of a run whose turns are over: an impossible or paused goal (its stderr line is printed already) or a
    ///     failed last turn ends it with code 1; otherwise the last turn's answer is delivered, also for an achieved goal.
    /// </summary>
    private int FinishOneShotRun(OneShotRun run, TurnResult result)
    {
        if (run.LastGoalStep is { Kind: GoalStepKind.Impossible or GoalStepKind.Paused } ended)
        {
            run.JsonLines?.Error(EndedGoalError(ended), ended.Canceled);

            return 1;
        }

        if (!result.IsSuccess)
        {
            run.JsonLines?.Error(result.IsCanceled ? "Turn canceled." : result.Error?.Message ?? "Turn failed.", result.IsCanceled);

            return 1;
        }

        DeliverAnswer(run.JsonLines, result.AssistantMessage?.Text ?? string.Empty);

        return 0;
    }

    /// <summary>The stream's error for a goal that ended the run as impossible or paused.</summary>
    private static string EndedGoalError(GoalStep ended)
    {
        return ended switch
        {
            { Kind: not GoalStepKind.Impossible } => $"goal paused: {ended.Text}",
            { Text.Length: > 0 } => $"goal impossible: {ended.Text}",
            _ => "goal impossible"
        };
    }

    /// <summary>
    ///     Delivers a successful run's answer: as the stream's <c>result</c>, as a one-shot terminal's final answer, or as
    ///     text on stdout ending in a line break.
    /// </summary>
    private void DeliverAnswer(JsonLinesOutput? jsonLines, string answer)
    {
        if (jsonLines != null)
        {
            // The stream is the Repl's own, so its result does not depend on which terminal this is.
            jsonLines.Result(answer);
        }
        else if (_terminal is OneShotTerminal oneShotTerminal)
        {
            oneShotTerminal.DeliverFinalAnswer(answer);
        }
        else if (!string.IsNullOrEmpty(answer))
        {
            _terminal.Write(answer);
            if (!answer.EndsWith('\n'))
            {
                _terminal.WriteLine();
            }
        }
    }

    /// <summary>
    ///     Whether the last provider-reported prompt tokens are over <c>context.handoffPercent</c> of the current
    ///     profile's <c>contextWindow</c> and have grown past the session's starting fill (its first reported prompt
    ///     tokens), so a session that starts over the threshold hands off only once it grows; false without a window or a
    ///     report.
    /// </summary>
    private bool IsOverHandoffPercent()
    {
        return CurrentProfile.ContextWindow is int window and > 0 && _promptTokens.Last is long tokens &&
               tokens * 100 > (long)HandoffPercent * window && _promptTokens.First is long startingFill && tokens > startingFill;
    }

    /// <summary>Whether the last provider-reported prompt tokens already fill the current profile's <c>contextWindow</c>.</summary>
    private bool IsContextFull()
    {
        return CurrentProfile.ContextWindow is int window and > 0 && _promptTokens.Last is long tokens && tokens >= window;
    }

    /// <summary>
    ///     A one-shot run's state across its turns: the stream and the session-switch callback it was started with, the next
    ///     prompt and its context blocks, the handoffs made against <c>context.maxHandoffs</c>, and the last goal check.
    /// </summary>
    private sealed class OneShotRun(JsonLinesOutput? jsonLines, Action? onSessionSwitched, int maxHandoffs)
    {
        public JsonLinesOutput? JsonLines { get; } = jsonLines;

        public Action? OnSessionSwitched { get; } = onSessionSwitched;

        public int MaxHandoffs { get; } = maxHandoffs;

        public int Handoffs { get; set; }

        public required string Prompt { get; set; }

        public required List<string> ContextBlocks { get; set; }

        public PromptProvenance? Provenance { get; set; }

        public GoalStep? LastGoalStep { get; set; }
    }
}
