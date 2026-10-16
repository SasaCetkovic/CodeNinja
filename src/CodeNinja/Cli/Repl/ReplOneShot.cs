using System.Globalization;
using CodeNinja.Config;
using CodeNinja.Providers;
using CodeNinja.Session;
using CodeNinja.Tools;

namespace CodeNinja.Cli;

public partial class Repl
{
    /// <summary>The effective <c>context.handoffPercent</c>: the setting, or its default.</summary>
    private int HandoffPercent => _settings.Context?.HandoffPercent ?? ContextSettings.DefaultHandoffPercent;

    /// <summary>
    ///     Executes a single one-shot prompt turn over <see cref="TurnLoop" /> (AD-14), persisting the exchange
    ///     units to <see cref="SessionStore" />.
    ///     Returns 0 on success (with the final answer delivered to stdout via terminal) or 1 on turn failure/cancellation.
    ///     With <c>--output-format jsonl</c>, the event stream starts here and ends with exactly one <c>result</c> or
    ///     <c>error</c>, also when an exception escapes. A run whose context fills up hands off to a fresh session and
    ///     continues there (FR28); the stream's tool events follow it. A prompt whose command word is <c>/goal</c> sets the
    ///     goal and runs it to its end; a missing, clear-word or too-long condition returns 2 before the stream starts.
    /// </summary>
    public async Task<int> RunOneShotAsync(string prompt, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var trimmedPrompt = prompt.Trim();

        // /goal is the only command a one-shot prompt can be; every other prompt is sent as typed.
        var goal = OneShotGoalCondition(trimmedPrompt, out var goalError);
        if (goalError != null)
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
    ///     rules (FR28). The last turn's answer is delivered. A turn stops for a handoff only while the run has made fewer
    ///     than <c>context.maxHandoffs</c>, so at the limit it continues in the current session; a too-long rejection at
    ///     the limit ends the run with code 1. While a goal is active (set here or restored by <c>--resume</c>), each
    ///     successful turn that did not hand off is checked, and a not-met verdict continues the run; an achieved goal
    ///     delivers the last turn's answer, an impossible or paused one ends the run with code 1.
    /// </summary>
    /// <param name="goalCondition">The condition of a <c>/goal</c> prompt, which is then the prompt; null for any other.</param>
    /// <param name="onSessionSwitched">Called after each handoff, once the fresh session is bound.</param>
    private async Task<int> RunOneShotCoreAsync(string trimmedPrompt, string? goalCondition, JsonLinesOutput? jsonLines, Action? onSessionSwitched, CancellationToken cancellationToken)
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
            jsonLines?.Error(PromptBlockReason(promptHookResult), false);

            return 1;
        }

        var skillHint = await SkillHintAsync(prompt, cancellationToken);
        var contextBlocks = PrepareTurnContextBlocks(promptHookResult, GoalDirectiveBlock(goalCondition), skillHint);

        var maxHandoffs = _settings.Context?.MaxHandoffs ?? ContextSettings.DefaultMaxHandoffs;
        var handoffs = 0;
        TurnResult result;
        GoalStep? goalStep = null;

        // Only a one-shot run's turns, Stop-hook continuations included, stop for a handoff, and only below the limit.
        _handOffAfterRound = () => handoffs < maxHandoffs && IsOverHandoffPercent();

        try
        {
            while (true)
            {
                var turnLoop = new TurnLoop(Session, Client, _terminal, Tools, ToolInvoker, _handOffAfterRound);
                result = await turnLoop.RunTurnAsync(prompt, _currentPrefix, cancellationToken, contextBlocks);
                result = await HandleStopHooksAsync(result, cancellationToken);

                var tooLong = !result.IsSuccess && !result.IsCanceled && ContextOverflow.IsContextTooLong(result.Error);

                if (!result.IsHandedOff && !tooLong)
                {
                    if (_goal is null)
                    {
                        break;
                    }

                    if (!result.IsSuccess)
                    {
                        PauseGoal(TurnPause(result));

                        break;
                    }

                    goalStep = await CheckGoalAsync(result.ToolCalls, cancellationToken);

                    if (goalStep.Value.Kind != GoalStepKind.Continue)
                    {
                        break;
                    }

                    // Like a Stop continuation: no UserPromptSubmit hook and no skill hint.
                    prompt = GoalCheck.ContinuationPrompt(goalStep.Value.Text);
                    contextBlocks = GoalContinuationBlocks();

                    continue;
                }

                // Only a too-long rejection gets here at the limit: the threshold no longer stops a turn there.
                if (handoffs >= maxHandoffs)
                {
                    var message = string.Create(CultureInfo.InvariantCulture,
                        $"the run reached context.maxHandoffs ({maxHandoffs}) and cannot hand off again");

                    _terminal.WriteError("Error: " + message);
                    if (_goal != null)
                    {
                        PauseGoal(TurnPause(result));
                    }

                    jsonLines?.Error(message, false);

                    return 1;
                }

                handoffs++;

                if (tooLong)

                    // Text the rejected response streamed was never committed, so it gets no assistant event.
                {
                    jsonLines?.ResponseDiscarded();
                }

                // The notes request carries the same transcript, so it is skipped when the context is already full.
                var outcome = await AutoHandoffAsync(tooLong || IsContextFull(), jsonLines, cancellationToken)
                    ;

                if (outcome.Canceled)
                {
                    if (_goal != null)
                    {
                        PauseGoal("the turn was canceled");
                    }

                    jsonLines?.Error("Handoff canceled.", true);

                    return 1;
                }

                if (!outcome.Continued)
                {
                    if (_goal != null)
                    {
                        PauseGoal("the turn failed");
                    }

                    jsonLines?.Error(outcome.Failure ?? "Handoff failed.", false);

                    return 1;
                }

                onSessionSwitched?.Invoke();

                // No UserPromptSubmit hook and no skill hint: the blocks are the mode, the handoff and SessionStart's.
                prompt = Handoff.ContinuePrompt;
                contextBlocks = PrepareTurnContextBlocks();
            }
        }
        finally
        {
            _handOffAfterRound = null;
        }

        // The stderr line is printed already; an achieved goal delivers the last turn's answer below.
        if (goalStep is { Kind: GoalStepKind.Impossible or GoalStepKind.Paused } ended)
        {
            var message = ended.Kind != GoalStepKind.Impossible ? $"goal paused: {ended.Text}"
                : ended.Text.Length > 0 ? $"goal impossible: {ended.Text}"
                : "goal impossible";
            jsonLines?.Error(message, ended.Canceled);

            return 1;
        }

        if (result.IsSuccess)
        {
            var answer = result.AssistantMessage?.Text ?? string.Empty;
            if (jsonLines != null)
            {
                // The stream is the Repl's own, so its result does not depend on which terminal this is.
                jsonLines.Result(answer);
            }
            else if (_terminal is OneShotTerminal oneShotTerminal)
            {
                oneShotTerminal.DeliverFinalAnswer(answer);
            }
            else
            {
                if (!string.IsNullOrEmpty(answer))
                {
                    _terminal.Write(answer);
                    if (!answer.EndsWith('\n'))
                    {
                        _terminal.WriteLine();
                    }
                }
            }

            return 0;
        }

        jsonLines?.Error(result.IsCanceled ? "Turn canceled." : result.Error?.Message ?? "Turn failed.", result.IsCanceled);

        return 1;
    }

    /// <summary>
    ///     FR28: whether the last provider-reported prompt tokens are over <c>context.handoffPercent</c> of the current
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
}
